using Azure.Core;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Security.KeyVault.Secrets;
using Azure.Storage.Blobs;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http.Features;
using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;

if (args is ["run-cloud-build", .. var taskArguments])
{
    using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(20));
    Environment.ExitCode = await CloudBuildTask.RunAsync(taskArguments, deadline.Token);
    return;
}

var builder = WebApplication.CreateBuilder(args);
var cloudMode = builder.Configuration.GetValue("Cloud:Enabled", false);
var workerMode = builder.Configuration.GetValue("RIVETLINE_STUDIO_WORKER", false);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 64 * 1024 * 1024);
builder.Services.ConfigureHttpJsonOptions(options => options.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));

if (!cloudMode && builder.Configuration.GetValue("RIVETLINE_CATALOG_HOST", false))
{
    builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = CatalogClient.Limit);
    var catalog = builder.Build();
    CatalogHost.Map(catalog);
    catalog.Run();
    return;
}

if (cloudMode)
{
    if (workerMode)
        throw new InvalidOperationException("Run the hosted web application and the build worker as separate services.");
    builder.AddCloudAccounts();
    var protection = builder.Services.AddDataProtection().SetApplicationName("Rivetline.Studio.Cloud");
    builder.Services.AddHttpContextAccessor();
    builder.Services.AddSingleton<RemoteNuGet>();
    builder.Services.AddSingleton<CloudWorkspaceAccess>();
    builder.Services.AddSingleton<CloudWorkspaceLock>();
    if (!builder.Environment.IsDevelopment())
    {
        var appIdentity = builder.Configuration["Cloud:ManagedIdentityClientId"];
        var credential = new ManagedIdentityCredential(appIdentity is { Length: > 0 }
            ? ManagedIdentityId.FromUserAssignedClientId(appIdentity)
            : ManagedIdentityId.SystemAssigned);
        var blobs = new BlobServiceClient(new Uri(CloudAuthentication.Required(builder.Configuration, "Cloud:StorageEndpoint")), credential);
        builder.Services.AddSingleton(blobs);
        protection.PersistKeysToAzureBlobStorage(blobs.GetBlobContainerClient("workspaces").GetBlobClient("auth/session-keys.xml"))
            .ProtectKeysWithAzureKeyVault(new Uri(CloudAuthentication.Required(builder.Configuration, "Cloud:KeyVaultKey")), credential);
        builder.Services.AddSingleton(new SecretClient(new Uri(CloudAuthentication.Required(builder.Configuration,
            "Cloud:KeyVault")), credential));
        builder.Services.AddSingleton<CloudWorkspaceFiles>();
        builder.Services.AddSingleton<TokenCredential>(credential);
        builder.Services.AddSingleton(new ServiceBusClient(
            CloudAuthentication.Required(builder.Configuration, "Cloud:ServiceBus"), credential));
        builder.Services.AddSingleton<CloudBuildJobs>();
        builder.Services.AddHttpClient<AzureBatchBuildRunner>().ConfigurePrimaryHttpMessageHandler(
            () => new HttpClientHandler { AllowAutoRedirect = false });
        builder.Services.AddHostedService<CloudBuildDispatcher>();
    }
    else
    {
        var keyRoot = Path.GetFullPath(CloudAuthentication.Required(builder.Configuration, "Cloud:KeyRing"));
        protection.PersistKeysToFileSystem(new DirectoryInfo(keyRoot));
    }
    builder.Services.AddScoped(services =>
    {
        var context = services.GetRequiredService<IHttpContextAccessor>().HttpContext;
        if (context?.Items[CloudWorkspaceAccess.WorkspaceKey] is not Guid workspaceId)
            throw new InvalidOperationException("A verified workspace membership is required.");
        return services.GetRequiredService<CloudWorkspaceAccess>().Open(workspaceId,
            context.Items[CloudWorkspaceAccess.CatalogKey] as string);
    });
}
else if (workerMode)
{
    builder.Services.AddHttpClient<CatalogClient>(client =>
    {
        client.MaxResponseContentBufferSize = CatalogClient.Limit;
        client.Timeout = TimeSpan.FromSeconds(20);
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    var secretRoot = Path.GetFullPath(builder.Configuration["RIVETLINE_FEED_SECRETS"] ?? "/credentials");
    builder.Services.AddDataProtection().SetApplicationName("Rivetline.Studio")
        .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(secretRoot, "keys")));
    builder.Services.AddSingleton<IFeedSecrets>(services => new FeedSecrets(secretRoot, services.GetRequiredService<IDataProtectionProvider>()));
    builder.Services.AddSingleton(services => new RegistrySecrets(secretRoot, services.GetRequiredService<IDataProtectionProvider>()));
    builder.Services.AddSingleton<ImagePublisher>();
    builder.Services.AddHttpClient("docker-hub", client =>
    {
        client.BaseAddress = new Uri("https://hub.docker.com/v2/namespaces/");
        client.MaxResponseContentBufferSize = 2 * 1024 * 1024;
    }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false });
    builder.Services.AddSingleton<RemoteNuGet>();
    builder.Services.AddSingleton<IDistributionBuilder, DistributionBuilder>();
    builder.Services.AddSingleton<Workspace>();
    builder.Services.AddSingleton<BuildQueue>();
    builder.Services.AddHostedService(services => services.GetRequiredService<BuildQueue>());
    builder.Services.AddHostedService(services => services.GetRequiredService<ImagePublisher>());
    builder.Services.AddSingleton<RuntimeValidator>();
    builder.Services.AddHostedService(services => services.GetRequiredService<RuntimeValidator>());
}
else
{
    var workerUrl = builder.Configuration["RIVETLINE_WORKER_URL"] ?? "http://worker:8080";
    foreach (var (name, timeout) in new[] { ("worker", TimeSpan.FromSeconds(30)),
                 ("dependency-review", TimeSpan.FromSeconds(120)), ("workspace-backup", Timeout.InfiniteTimeSpan) })
    {
        builder.Services.AddHttpClient(name, client =>
        {
            client.BaseAddress = new Uri(workerUrl, UriKind.Absolute);
            client.Timeout = timeout;
        }).ConfigurePrimaryHttpMessageHandler(() => new HttpClientHandler { AllowAutoRedirect = false });
    }
}

var app = builder.Build();
app.MapGet("/health", () => Results.Ok());

if (cloudMode)
{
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
            var workspaceLock = context.RequestServices.GetRequiredService<CloudWorkspaceLock>();
            await workspaceLock.RunAsync(workspace.Id, async () =>
            {
                if (context.RequestServices.GetService<CloudWorkspaceFiles>() is { } files)
                    await files.RunAsync(workspace.Id, context, () => next(context));
                else
                    await next(context);
            }, context.RequestAborted);
            return;
        }
        await next(context);
    });

    app.MapCloudAccounts();
    app.UseDefaultFiles();
    app.UseStaticFiles();
}

if (workerMode || cloudMode)
{
    app.Use(async (context, next) =>
    {
        try
        {
            await next(context);
        }
        catch (GitBranchChangedException error)
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsJsonAsync(new { error = error.Message });
        }
        catch (Exception error) when (error is ArgumentException or BadHttpRequestException or JsonException)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new { error = error.Message });
        }
        catch (FileNotFoundException)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            await context.Response.WriteAsJsonAsync(new { error = "This workspace item could not be found." });
        }
    });

    var api = app.MapGroup(cloudMode ? "/api/w/{workspaceId:guid}" : "/api");
    api.MapGet("/settings", (Workspace workspace) => workspace.Settings);
    api.MapGet("/workspace-backup", (HttpContext context, Workspace workspace, CancellationToken token) =>
    {
        ConfigureBackupTransfer(context);
        return Results.File(workspace.ExportWorkspace(token), "application/zip", $"rivetline-workspace-{DateTime.UtcNow:yyyy-MM-dd}.zip");
    });
    api.MapPost("/workspace-backup", (HttpContext context, Workspace workspace, CancellationToken token) =>
    {
        ConfigureBackupTransfer(context);
        return workspace.ImportWorkspaceAsync(context.Request.Body, token);
    });
    api.MapGet("/dependency-source-rules", (Workspace workspace) => workspace.SourceRules());
    api.MapPost("/dependency-source-rules", (SourceRule[] rules, Workspace workspace) => workspace.SaveSourceRules(rules));
    api.MapPost("/dependency-reviews", (DependencyRequest request, Workspace workspace, CancellationToken token) =>
        workspace.ReviewDependenciesAsync(request, token));
    api.MapGet("/dependency-reviews/{id:guid}", (Guid id, Workspace workspace) => workspace.GetDependencyReview(id));
    api.MapGet("/bases", (Workspace workspace) => workspace.BaseImages());
    api.MapPost("/bases", (BaseImageInput input, Workspace workspace) => workspace.RegisterBase(input));
    api.MapPost("/bases/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveBase(id, input.Archived));
    api.MapPost("/bases/trash", (TrashBatchInput input, Workspace workspace) =>
        Workspace.MoveToTrash(input, id => workspace.ArchiveBase(id, true)));
    api.MapGet("/package-sources", (Workspace workspace) => workspace.PackageSources());
    api.MapPost("/package-sources", (SourceInput input, Workspace workspace, CancellationToken token) =>
        workspace.CreateSourceAsync(input, token));
    api.MapPost("/package-sources/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveSource(id, input.Archived));
    api.MapPost("/package-sources/trash", (TrashBatchInput input, Workspace workspace) =>
        Workspace.MoveToTrash(input, id =>
        {
            if (id == Guid.Empty)
                throw new FileNotFoundException();
            workspace.ArchiveSource(id, true);
        }));
    api.MapPost("/package-sources/{id:guid}/credentials", (Guid id, FeedCredentials input, Workspace workspace, CancellationToken token) =>
        workspace.UpdateCredentialsAsync(id, input, token));
    api.MapGet("/package-sources/{id:guid}/packages", (Guid id, Workspace workspace) => workspace.Packages(id));
    api.MapPost("/package-sources/{id:guid}/packages/archive", (Guid id, PackageArchiveInput input, Workspace workspace) =>
        workspace.ArchivePackage(id, input));
    api.MapGet("/package-sources/{id:guid}/browse", (Guid id, string? query, bool? prerelease, int? offset, Workspace workspace, CancellationToken token) =>
        workspace.BrowseAsync(id, query, prerelease ?? false, offset ?? 0, token));
    api.MapGet("/package-sources/{id:guid}/search", (Guid id, string query, bool? prerelease, Workspace workspace, CancellationToken token) =>
        workspace.SearchAsync(id, query, prerelease ?? false, token));
    api.MapGet("/package-sources/{id:guid}/versions", (Guid id, string package, bool? prerelease, Workspace workspace, CancellationToken token) =>
        workspace.VersionsAsync(id, package, prerelease ?? false, token));
    api.MapPost("/package-sources/{id:guid}/packages", (Guid id, HttpRequest request, Workspace workspace, CancellationToken token) =>
        workspace.AddPackageAsync(id, request.Body, token));
    api.MapGet("/editions", (Workspace workspace) => workspace.Editions());
    api.MapPost("/editions", (EditionInput input, Workspace workspace) => workspace.Create(input));
    api.MapPost("/editions/{id:guid}", (Guid id, EditionInput input, Workspace workspace) => workspace.Save(id, input));
    api.MapPost("/editions/{id:guid}/duplicate", (Guid id, EditionName input, Workspace workspace) => workspace.Duplicate(id, input.Name));
    api.MapPost("/editions/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveEdition(id, input.Archived));
    api.MapPost("/editions/trash", (TrashBatchInput input, Workspace workspace) =>
        Workspace.MoveToTrash(input, id => workspace.ArchiveEdition(id, true)));
    if (workerMode)
    {
        api.MapGet("/catalogs", (CatalogClient client) => client.Sources());
        api.MapGet("/catalogs/{source}", (string source, CatalogClient client, CancellationToken token) => client.ListAsync(source, token));
        api.MapPost("/catalogs/{source}/{action}", (string source, string action, CatalogSelection selection,
            CatalogClient client, Workspace workspace, CancellationToken token) =>
            workspace.ShareAsync(client, source, action, selection, token));
        api.MapGet("/contributions", (Workspace workspace) => workspace.Contributions());
        api.MapPost("/contributions/preview", (LocalContribution input, Workspace workspace, CancellationToken token) =>
            workspace.ContributionAsync(input, false, token));
        api.MapPost("/contributions", (LocalContribution input, Workspace workspace, CancellationToken token) =>
            workspace.ContributionAsync(input, true, token));
        api.MapGet("/discovery", (Guid? reviewId, Workspace workspace) => workspace.Discovery(reviewId));
        api.MapPost("/discovery/inspect", (DiscoveryRequest input, Workspace workspace, CancellationToken token) =>
            workspace.DiscoverPackageAsync(input, token));
        api.MapGet("/host-mappings", (Workspace workspace) => workspace.LocalMappings());
        api.MapPost("/host-mappings/preview", (LocalHostMapping input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewMappingAsync(input, token));
        api.MapPost("/host-mappings", (LocalHostMapping input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewMappingAsync(input, token, save: true));
        api.MapGet("/capabilities", (Workspace workspace) => workspace.LocalCapabilities());
        api.MapPost("/capabilities/preview", (LocalCapability input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewCapabilityAsync(input, token));
        api.MapPost("/capabilities", (LocalCapability input, Workspace workspace, CancellationToken token) =>
            workspace.PreviewCapabilityAsync(input, token, save: true));
        api.MapGet("/capabilities/{key}/export", (string key, Workspace workspace, CancellationToken token) =>
            workspace.ExportCapabilityAsync(key, token));
        api.MapGet("/presets", (Workspace workspace) => workspace.LocalPresets());
        api.MapPost("/presets", (SavePreset request, Workspace workspace, CancellationToken token) =>
            workspace.SavePresetAsync(request, token));
        api.MapGet("/presets/{key}/export", (string key, Workspace workspace) =>
            Results.File(JsonSerializer.SerializeToUtf8Bytes(workspace.ExportPreset(key), new JsonSerializerOptions(JsonSerializerDefaults.Web)
                { PropertyNamingPolicy = V1Names.Instance, WriteIndented = true }), "application/json", key + ".preset.json"));
        api.MapPost("/presets/import", (JsonElement bundle, Workspace workspace, CancellationToken token) =>
            workspace.ImportPresetAsync(bundle, token));
        api.MapGet("/host-pairs", (Workspace workspace) => workspace.HostPairs());
        api.MapPost("/host-pairs", (RegisterHostPair request, Workspace workspace, CancellationToken token) =>
            workspace.RegisterPairAsync(request, token));
        api.MapGet("/composition-inspection", (string? hostPair, Workspace workspace, CancellationToken token) =>
            workspace.InspectCompositionAsync(hostPair, token));
        api.MapPost("/composition-reviews", (Composition intent, Workspace workspace, CancellationToken token) =>
            workspace.ReviewCompositionAsync(intent, token));
        api.MapGet("/git-repositories", (Workspace workspace) => workspace.GitLinks());
        api.MapPost("/git-repositories", (GitLinkInput input, Workspace workspace, CancellationToken token) =>
            workspace.LinkGitAsync(input, token));
        api.MapPost("/git-repositories/{id:guid}/unlink", (Guid id, Workspace workspace) =>
        {
            workspace.UnlinkGit(id);
            return Results.Ok(new { unlinked = true });
        });
        api.MapGet("/git-repositories/{id:guid}/recipes", (Guid id, Workspace workspace, CancellationToken token) =>
            workspace.ReadGitFolderAsync(id, token));
        api.MapGet("/git-repositories/{id:guid}/recipe", (Guid id, string path, Workspace workspace, CancellationToken token) =>
            workspace.ReadGitRecipeAsync(id, path, token));
        api.MapPost("/git-repositories/{id:guid}/recipe", (Guid id, GitRecipeChange change, Workspace workspace, CancellationToken token) =>
            workspace.PushGitRecipeAsync(id, change, token));
        api.MapPost("/editions/{id:guid}/builds", async (Guid id, string? approval, BuildQueue queue, CancellationToken token) =>
            Results.Accepted(value: await queue.EnqueueAsync(id, approval, token)));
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
        api.MapPost("/builds/{id:guid}/validate-runtime", (Guid id, RuntimeValidator validator) =>
            Results.Accepted($"/api/builds/{id}", validator.Enqueue(id)));
        api.MapPost("/trash/delete-preview", (PlanTrashDeletion input, Workspace workspace) => workspace.PreviewTrashDeletion(input));
        api.MapPost("/trash/delete", (ConfirmTrashDeletion input, Workspace workspace) =>
        {
            try
            {
                return Results.Ok(workspace.DeleteTrash(input));
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                return Results.Json(new { error = "Studio could not access the workspace storage. Review Trash before trying again." },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            }
        });
    }

    if (cloudMode && !app.Environment.IsDevelopment())
    {
        var builds = api.MapGroup("");
        builds.MapGet("/editions/{id:guid}/builds", async (Guid workspaceId, Guid id, CloudBuildJobs jobs, CancellationToken token) =>
            Results.Ok(await jobs.ListAsync(workspaceId, id, token)));
        builds.MapGet("/builds", async (Guid workspaceId, CloudBuildJobs jobs, CancellationToken token) =>
            Results.Ok(await jobs.ListAsync(workspaceId, null, token)));
        builds.MapGet("/builds/{id:guid}", async (Guid workspaceId, Guid id, CloudBuildJobs jobs, CancellationToken token) =>
            await jobs.GetAsync(new CloudBuildMessage(workspaceId, id), token) is { } build ? Results.Ok(build) : Results.NotFound());
        builds.MapPost("/builds/{id:guid}/archive", async (Guid workspaceId, Guid id, ArchiveInput input, CloudBuildJobs jobs, CancellationToken token) =>
            await jobs.ArchiveAsync(new CloudBuildMessage(workspaceId, id), input.Archived, token) is { } build
                ? Results.Ok(build) : Results.NotFound());
        builds.MapPost("/builds/trash", (Guid workspaceId, TrashBatchInput input, CloudBuildJobs jobs, CancellationToken token) =>
            jobs.MoveToTrashAsync(workspaceId, input, token));
        api.MapPost("/trash/restore", (Guid workspaceId, RestoreTrashInput input, Workspace workspace, CloudBuildJobs jobs, CancellationToken token) =>
            workspace.RestoreTrashAsync(input, token, (ids, requestToken) => jobs.SetArchivedAsync(workspaceId, ids, false, requestToken)));
        builds.MapPost("/editions/{id:guid}/builds", async (Guid workspaceId, Guid id, Workspace workspace, CloudBuildJobs jobs, CancellationToken token) =>
            Results.Accepted(value: await jobs.StageAsync(workspaceId, workspace, id, token)));
        builds.MapGet("/builds/{id:guid}/downloads/{kind}", (Guid workspaceId, Guid id, string kind, CloudBuildJobs jobs, CancellationToken token) =>
            jobs.DownloadAsync(new CloudBuildMessage(workspaceId, id), kind, token));
    }
    else
    {
        api.MapGet("/editions/{id:guid}/builds", (Guid id, Workspace workspace) => workspace.Builds(id));
        if (cloudMode)
            api.MapPost("/editions/{id:guid}/builds", () => Results.Json(new
            {
                error = "Hosted image builds are unavailable."
            }, statusCode: StatusCodes.Status503ServiceUnavailable));
        api.MapGet("/builds", (Workspace workspace) => workspace.Builds());
        api.MapGet("/builds/{id:guid}", (Guid id, Workspace workspace) => workspace.Build(id));
        api.MapPost("/builds/{id:guid}/archive", (Guid id, ArchiveInput input, Workspace workspace) => workspace.ArchiveBuild(id, input.Archived));
        api.MapPost("/builds/trash", (TrashBatchInput input, Workspace workspace) =>
            Workspace.MoveToTrash(input, id => workspace.ArchiveBuild(id, true)));
        api.MapPost("/trash/restore", (RestoreTrashInput input, Workspace workspace, CancellationToken token) =>
            workspace.RestoreTrashAsync(input, token));
        api.MapGet("/builds/{id:guid}/downloads/{kind}", (Guid id, string kind, Workspace workspace) =>
            workspace.Download(id, kind) is { } download
                ? Results.File(download.Path, download.ContentType, download.Name, enableRangeProcessing: true)
                : Results.NotFound());
    }
}
else
{
    app.Use(async (context, next) =>
    {
        var host = context.Request.Host.Host;
        if (host is not ("127.0.0.1" or "localhost"))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }
        context.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
        await next(context);
    });
    app.UseDefaultFiles();
    app.UseStaticFiles();
    app.MapMethods("/api/{**path}", ["GET", "POST"], async (HttpContext context, IHttpClientFactory clients) =>
    {
        var request = context.Request;
        if (HttpMethods.IsPost(request.Method) && request.Headers["X-Rivetline-Studio"] != "1")
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        var workspaceBackup = request.Path == "/api/workspace-backup";
        if (workspaceBackup)
            ConfigureBackupTransfer(context);
        using var target = new HttpRequestMessage(new HttpMethod(request.Method),
            new Uri(request.Path.ToUriComponent() + request.QueryString.ToUriComponent(), UriKind.Relative));
        if (HttpMethods.IsPost(request.Method) && request.ContentType is { } contentType)
        {
            target.Content = new StreamContent(request.Body);
            target.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
        }
        if (request.Headers.Range is { Count: > 0 } range)
            target.Headers.TryAddWithoutValidation("Range", range.ToArray());

        try
        {
            var clientName = workspaceBackup || request.Path == "/api/trash/delete" ? "workspace-backup" :
                request.Path == "/api/dependency-reviews" || request.Path == "/api/composition-reviews" ||
                request.Path.StartsWithSegments("/api/catalogs") || request.Path.StartsWithSegments("/api/presets") ||
                request.Path == "/api/host-pairs" ||
                request.Path.StartsWithSegments("/api/git-repositories") || request.Query.ContainsKey("approval") ? "dependency-review" : "worker";
            using var response = await clients.CreateClient(clientName).SendAsync(
                target, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
            context.Response.StatusCode = (int)response.StatusCode;
            foreach (var header in response.Content.Headers)
                context.Response.Headers[header.Key] = header.Value.ToArray();
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
        catch (HttpRequestException) when (!context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            await context.Response.WriteAsJsonAsync(new { error = "The build worker is unavailable. Check the Compose worker service." });
        }
        catch (OperationCanceledException) when (!context.RequestAborted.IsCancellationRequested && !context.Response.HasStarted)
        {
            context.Response.StatusCode = StatusCodes.Status504GatewayTimeout;
            await context.Response.WriteAsJsonAsync(new { error = "The worker did not respond in time. Try again." });
        }
    });
}

app.Run();

static void ConfigureBackupTransfer(HttpContext context)
{
    if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
        limit.MaxRequestBodySize = Workspace.MaxBackupBytes;
    context.Response.Headers.CacheControl = "no-store";
}
