using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using ValenceWorks.Rivetline;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;

// Test-only identity, attached to the disposable loopback test host.
internal sealed class CloudConnectionCheck : IStartupFilter
{
    internal Guid? Account { get; set; }
    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        app.Use(async (context, run) =>
        {
            if (Account is { } id)
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("urn:rivetline:account", id.ToString())], "test"));
            await run(context);
        });
        next(app);
    };

    internal async Task RunAsync(HttpClient client, IServiceProvider services)
    {
        var accounts = services.GetRequiredService<CloudAccounts>();
        var data = services.GetRequiredService<NpgsqlDataSource>();
        Task<Guid> User() => accounts.AccountAsync(new("https://example.test", Guid.NewGuid().ToString()), default);
        var owner = await User();
        var member = await User();
        var a = (await accounts.CreateAsync(owner, new("First"), default)).Id;
        var b = (await accounts.CreateAsync(owner, new("Second"), default)).Id;
        var invite = await accounts.InviteAsync(owner, a, default);
        await accounts.JoinAsync(member, invite!, default);
        var config = services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        Check(!CloudConnections.Enabled(config, a));
        config["Cloud:ConnectionWorkspaces"] = a.ToString();
        Check(CloudConnections.Enabled(config, a) && !CloudConnections.Enabled(config, b));
        var first = new CloudConnections(a, data, services);
        var second = new CloudConnections(b, data, services);
        var path = $"/api/w/{a}";
        client.DefaultRequestHeaders.Add("X-Rivetline-Studio", "1");
        Check((await client.GetAsync(path + "/registries")).StatusCode == HttpStatusCode.Unauthorized);
        Check((await client.GetAsync(path + "/workspace-summary")).StatusCode == HttpStatusCode.Unauthorized);
        var feed = new SourceInput("Internal", FeedKind.NuGet,
            "https://pkgs.dev.azure.com/team/project/_packaging/private/nuget/v3/index.json", 3, new("test", "fixture"));
        config["Cloud:PrivateFeeds"] = "true";
        Account = member;
        Check((await client.GetAsync($"/api/w/{b}/workspace-summary")).StatusCode == HttpStatusCode.NotFound);
        var summary = await client.GetFromJsonAsync<JsonElement>(path + "/workspace-summary");
        Check(!summary.GetProperty("settings").GetProperty("feedOwner").GetBoolean());
        foreach (var (field, resource) in new[] { ("recipes", "editions"), ("sources", "package-sources"), ("bases", "bases"), ("builds", "builds") })
        {
            var original = await client.GetFromJsonAsync<JsonElement>(path + "/" + resource);
            Check(JsonElement.DeepEquals(summary.GetProperty(field), original));
        }
        Check((await client.PostAsJsonAsync(path + "/package-sources", feed)).StatusCode == HttpStatusCode.BadRequest);
        Account = owner;
        Check((await client.PostAsJsonAsync($"/api/w/{b}/package-sources", feed)).StatusCode == HttpStatusCode.BadRequest);
        Check((await client.GetFromJsonAsync<JsonElement>(path + "/settings")).GetProperty("privateFeeds").GetBoolean());
        var pin = new RegisterCloudBase("Test", "docker.io/team/demo@sha256:" + new string('a', 64), Guid.Empty);
        Account = owner;
        Check((await client.PostAsJsonAsync($"/api/w/{b}/bases/registry", pin)).StatusCode == HttpStatusCode.Forbidden);
        Account = member;
        Check((await client.PostAsJsonAsync(path + "/bases/registry", pin)).StatusCode == HttpStatusCode.Forbidden);
        foreach (var route in new[] { "/registries", "/git-repositories" })
        {
            Check((await client.GetAsync(path + route)).StatusCode == HttpStatusCode.Forbidden);
            Check((await client.PostAsJsonAsync(path + route, new { })).StatusCode == HttpStatusCode.Forbidden);
            Check((await client.GetAsync($"/api/w/{b}" + route)).StatusCode == HttpStatusCode.NotFound);
        }
        Account = owner;
        Check((await client.GetAsync($"/api/w/{b}/registries")).StatusCode == HttpStatusCode.Forbidden);
        config["Cloud:ConnectionWorkspaces"] = "*";
        var input = new RegisterRegistry("Team", "docker.io", "team", new("team", "test-token"));
        var result = await client.PostAsJsonAsync(path + "/registries", input);
        result.EnsureSuccessStatusCode();
        var registry = (await result.Content.ReadFromJsonAsync<RegistryEntry>())!;
        Check(!JsonSerializer.Serialize(first.List<RegistryEntry>()).Contains("test-token", StringComparison.Ordinal));
        Check(first.Secrets("registry").Read(registry.Id) == input.Credentials &&
            !first.Secrets("git").Exists(registry.Id) && !second.Secrets("registry").Exists(registry.Id));
        Check((await client.GetFromJsonAsync<RegistryEntry[]>($"/api/w/{b}/registries"))!.Length == 0);
        Check((await client.PostAsJsonAsync($"/api/w/{b}/registries/{registry.Id}/remove", new { })).StatusCode == HttpStatusCode.NotFound);
        Check((await client.PostAsJsonAsync(path + "/registries", input with { Host = "registry.example.org" })).StatusCode == HttpStatusCode.BadRequest);
        Check((await client.PostAsJsonAsync(path + "/git-repositories",
            new GitLinkInput("https://example.org/team/project", "main", "recipes", null, null))).StatusCode == HttpStatusCode.BadRequest);
        var github = new GitLink(Guid.NewGuid(), "https://github.com/team/demo", "main", "recipes", true);
        first.Insert(github.Id, github);
        first.Secrets("git").Save(github.Id, new("team", "test-git"));
        Check((await client.GetFromJsonAsync<GitLink[]>(path + "/git-repositories"))!.Single() == github);
        Check(second.List<GitLink>().Length == 0 && !second.Secrets("git").Exists(github.Id));
        (await client.PostAsJsonAsync(path + $"/git-repositories/{github.Id}/unlink", new { })).EnsureSuccessStatusCode();
        Check(first.List<GitLink>().Length == 0 && !first.Secrets("git").Exists(github.Id));
        await CloudRegistryCheck.RunAsync(client, services, first, b);
        first.Change(registry.Id, new("team", "rotated"));
        Check(first.Secrets("registry").Read(registry.Id).Secret == "rotated");
        await PublishAsync(services, data, accounts, first, owner, member, registry);
        first.Change(registry.Id, null);
        Check(!first.Secrets("registry").Exists(registry.Id) && first.List<RegistryEntry>().Length == 0);
        Account = null;
        Console.WriteLine("Passed hosted connection roles, workspace and purpose isolation, rotation, removal and durable publish checks.");
    }

    private static async Task PublishAsync(IServiceProvider services, NpgsqlDataSource data, CloudAccounts accounts,
        CloudConnections store, Guid owner, Guid member, RegistryEntry registry)
    {
        using var uploads = new InputUploads();
        var blobs = new Azure.Storage.Blobs.BlobServiceClient(new Uri("https://storage.example.test"),
            new Azure.Storage.Blobs.BlobClientOptions { Transport = new Azure.Core.Pipeline.HttpClientTransport(uploads) });
        var jobs = new CloudBuildJobs(data, blobs, services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>(),
            services.GetRequiredService<ValenceWorks.Rivetline.Studio.Entitlements.IStudioEntitlements>());
        var publisher = new CloudPublisher(data, jobs, accounts, services, NullLogger<CloudPublisher>.Instance);
        const string recipe = "{\r\n}\r\n";
        var hash = "sha256:" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(recipe)));
        var receipt = new DistributionBuildReceipt(1, "1.1.0", hash, "lock", new("example", "revision"),
            [new("hello", "linux/amd64", "base", "digest", "manifest", "config", "hello.oci.tar", "archive", [])],
            new("sdk", "buildx", "builder", []));
        var build = new StudioBuild(Guid.NewGuid(), new(Guid.NewGuid(), "Hello", "linux/amd64", true),
            DateTimeOffset.UtcNow, BuildStatus.Verified, Receipt: receipt);
        using var stream = new MemoryStream();
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, true))
        using (var writer = new StreamWriter(zip.CreateEntry("recipe.json").Open())) writer.Write(recipe);
        stream.Position = 0;
        using (var zip = new ZipArchive(stream))
        {
            Check(CloudConnections.ReadRecipe(build, zip).Content == recipe);
            try { CloudConnections.ReadRecipe(build with { Receipt = receipt with { RecipeSha256 = "wrong" } }, zip); Check(false); }
            catch (ArgumentException) { }
        }
        await using var command = data.CreateCommand("""
            INSERT INTO rivetline.builds(workspace_id,id,state,document) VALUES ($1,$2,'Verified',$3::jsonb)
            """);
        command.Parameters.AddWithValue(store.WorkspaceId);
        command.Parameters.AddWithValue(build.Id);
        command.Parameters.AddWithValue(JsonSerializer.Serialize(build, CloudBuildJobs.Json));
        await command.ExecuteNonQueryAsync();
        var message = new CloudBuildMessage(store.WorkspaceId, build.Id);
        var request = new PushRequest(registry.Id, "first", [new("hello", "hello")]);
        async Task Reject(Guid user)
        {
            try { await jobs.QueuePublishAsync(store, build.Id, request, user, default); Check(false); }
            catch (ArgumentException) { }
        }
        await Reject(member);
        var pending = await jobs.QueuePublishAsync(store, build.Id, request, owner, default);
        Check(pending.Push?.Status == PushStatus.Queued && await jobs.ArchiveAsync(message, true, default) is null);
        await Reject(owner);
        try { store.Change(registry.Id, null); Check(false); } catch (ArgumentException) { }
        await using var expire = data.CreateCommand("""
            UPDATE rivetline.builds SET publish_since = now() - interval '26 minutes',
                document = jsonb_set(document,'{push,status}','"Running"') WHERE workspace_id = $1 AND id = $2
            """);
        expire.Parameters.AddWithValue(store.WorkspaceId);
        expire.Parameters.AddWithValue(build.Id);
        await expire.ExecuteNonQueryAsync();
        await publisher.RunNextAsync(default);
        Check(await jobs.GetAsync(message, default) is { Status: BuildStatus.Verified, Push.Status: PushStatus.Interrupted });
        await jobs.QueuePublishAsync(store, build.Id, request, owner, default);
        // The input-only storage fixture rejects OCI downloads. Never publish without the verified bytes.
        await publisher.RunNextAsync(default);
        Check(await jobs.GetAsync(message, default) is { Status: BuildStatus.Verified, Push.Status: PushStatus.Failed });

        var pair = receipt with { Targets = [receipt.Targets.Single(),
            receipt.Targets.Single() with { Name = "studio", Archive = "studio.oci.tar" }] };
        build = build with { Id = Guid.NewGuid(), Receipt = pair };
        command.Parameters[1].Value = build.Id;
        command.Parameters[2].Value = JsonSerializer.Serialize(build, CloudBuildJobs.Json);
        await command.ExecuteNonQueryAsync();
        message = new(store.WorkspaceId, build.Id);
        await Reject(owner); // missing second destination
        request = request with { Images = [new("hello", "same"), new("studio", "same")] };
        await Reject(owner);
        request = request with { Images = [new("studio", "ui"), new("hello", "service")] };
        await Reject(member);
        var pairJob = await jobs.QueuePublishAsync(store, build.Id, request, owner, default);
        Check(pairJob.Push is { Status: PushStatus.Waiting, Images.Length: 2 } && await jobs.ArchiveAsync(message, true, default) is null);
        await publisher.RunNextAsync(default);
        Check(await jobs.GetAsync(message, default) is { Status: BuildStatus.Verified, Push.Status: PushStatus.Failed,
            Push.Images.Length: 2 });
    }

    private static void Check(bool condition, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!condition) throw new InvalidOperationException($"Cloud connection check failed on line {line}");
    }
}
