using System.IO.Compression;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Configuration;
using ValenceWorks.Rivetline.Studio;

internal static class CloudFeedCheck
{
    private const string Index = "https://pkgs.dev.azure.com/team/Private%20Project/_packaging/demo/nuget/v3/index.json";
    private const string User = "test-user";

    private sealed class Handshake : HttpClientHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Check(!AllowAutoRedirect && request.RequestUri?.AbsoluteUri == Index);
            var auth = request.Headers.Authorization;
            Check(auth?.Scheme == "Basic");
            var pair = Encoding.UTF8.GetString(Convert.FromBase64String(auth!.Parameter!));
            return Task.FromResult(new HttpResponseMessage(pair is "test-user:initial-secret" or "test-user:rotated-secret"
                ? HttpStatusCode.OK : HttpStatusCode.Unauthorized)
            {
                Content = new StringContent("""{"version":"3.0.0","resources":[]}""")
            });
        }
    }

    internal static async Task RunAsync()
    {
        var temp = Directory.CreateTempSubdirectory("cloud-feeds-");
        try
        {
            var config = new ConfigurationManager
            {
                ["Cloud:Enabled"] = "true", ["Cloud:PrivateFeeds"] = "true",
                ["RIVETLINE_WORKSPACE"] = Path.Combine(temp.FullName, "catalog")
            };
            var vault = new FeedSecrets(Path.Combine(temp.FullName, "private"), new EphemeralDataProtectionProvider());
            Workspace Open(bool owner = true) => new(config, vault, new RemoteNuGet(() => new Handshake()),
                canManageTemplates: owner, connectionOwner: owner);
            var owner = Open();
            var member = Open(false);
            var input = new SourceInput("Private", FeedKind.NuGet, Index, 3, new(User, "initial-secret"));
            foreach (var address in new[] { Index, "https://pkgs.dev.azure.com/team/_packaging/demo@Release/nuget/v3/index.json",
                         "https://f.feedz.io/team/library/nuget/index.json", "https://nuget.pkg.github.com/team/index.json" })
                Check(ManagedFeed.Supports(address));
            foreach (var bad in new[] { "https://nuget.example.org/index.json", "https://pkgs.dev.azure.com.example.org/team/_packaging/demo/nuget/v3/index.json",
                         "https://f.feedz.io/org/other%2Fname/nuget/index.json", Index + "?token=secret", Index + "#token",
                         Index.Replace("https://", "http://"), Index.Replace("https://", "https://user:pass@") })
                await Reject(() => owner.CreateSourceAsync(input with { Location = bad }, default));
            await Reject(() => Open(false).CreateSourceAsync(input, default));
            await Reject(() => owner.CreateSourceAsync(input with { Credentials = null }, default));
            await Reject(() => owner.CreateSourceAsync(input with { Protocol = 2 }, default));
            await Reject(() => owner.CreateSourceAsync(input with { Credentials = new(User, "wrong") }, default));
            config["Cloud:PrivateFeeds"] = "false";
            await Reject(() => owner.CreateSourceAsync(input, default));
            config["Cloud:PrivateFeeds"] = "true";
            var saved = await owner.CreateSourceAsync(input, default);
            Check(saved.Authenticated && vault.Read(saved.Id).BoundFeed == Index);
            Check(!JsonSerializer.Serialize(saved).Contains("secret", StringComparison.Ordinal));
            await Reject(() => member.UpdateCredentialsAsync(saved.Id, input.Credentials!, default));
            await Reject(() => member.BrowseAsync(saved.Id, "", false, 0, default));
            await Reject(() => owner.UpdateCredentialsAsync(saved.Id, new(User, "wrong"), default));
            Check(vault.Read(saved.Id).Secret == "initial-secret");
            await owner.UpdateCredentialsAsync(saved.Id, new(User, "rotated-secret"), default);
            Check(vault.Read(saved.Id).Secret == "rotated-secret");
            using (var backup = owner.ExportWorkspace(default))
            {
                using (var zip = new ZipArchive(backup, ZipArchiveMode.Read, true))
                    foreach (var file in zip.Entries)
                    {
                        using var stream = new StreamReader(file.Open());
                        var text = await stream.ReadToEndAsync();
                        Check(!text.Contains("rotated-secret") && !text.Contains(User));
                    }
                backup.Position = 0;
                var restored = new Workspace(new ConfigurationManager
                {
                    ["Cloud:Enabled"] = "true", ["Cloud:PrivateFeeds"] = "true",
                    ["RIVETLINE_WORKSPACE"] = Path.Combine(temp.FullName, "import")
                }, new FeedSecrets(Path.Combine(temp.FullName, "other"), new EphemeralDataProtectionProvider()),
                    new RemoteNuGet(), canManageTemplates: true, connectionOwner: true);
                Check((await restored.ImportWorkspaceAsync(backup, default)).CredentialsRequired == 1);
                await Reject(() => restored.BrowseAsync(saved.Id, "", false, 0, default));
            }
            vault.Save(saved.Id, vault.Read(saved.Id) with { BoundFeed = Index.Replace("demo", "other") });
            await Reject(() => owner.BrowseAsync(saved.Id, "", false, 0, default));
            owner.DisconnectFeed(saved.Id);
            Check(!vault.Exists(saved.Id) && owner.GetSource(saved.Id).Authenticated);
            await Reject(() => owner.VersionsAsync(saved.Id, "Sample", false, default));
            Console.WriteLine("Passed hosted private feed policy, owner access, rotation, backup, binding and disconnect.");
        }
        finally { temp.Delete(true); }
    }

    private static async Task Reject(Func<Task> work)
    {
        try { await work(); }
        catch (FeedConnectionException) { return; }
        throw new InvalidOperationException("Expected private feed rejection.");
    }

    private static void Check(bool condition)
    {
        if (!condition) throw new InvalidOperationException("Cloud feed assertion failed.");
    }
}
