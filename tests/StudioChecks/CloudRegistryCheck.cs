using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ValenceWorks.Rivetline.Studio;
using ValenceWorks.Rivetline.Studio.Cloud;

internal static class CloudRegistryCheck
{
    internal static async Task RunAsync(HttpClient client, IServiceProvider services, CloudConnections store, Guid other)
    {
        if (OperatingSystem.IsWindows()) return;
        var path = Environment.GetEnvironmentVariable("PATH");
        var root = Directory.CreateTempSubdirectory("registry-fixture-");
        try
        {
            var registry = store.Register(new("Orders", "orders.azurecr.io", "team", new("reader", "fixture-only")));
            var api = $"/api/w/{store.WorkspaceId}/bases";
            var access = services.GetRequiredService<CloudWorkspaceAccess>();
            Workspace Open() => access.Open(store.WorkspaceId, null, owner: true);
            var config = services.GetRequiredService<IConfiguration>();
            var sample = config["RIVETLINE_SAMPLE"]!;
            File.WriteAllText(Path.Combine(sample, "Dockerfile"), "FROM rivetline-base\n");
            File.WriteAllText(Path.Combine(sample, "nuplane.imagebuilder.examples.hello.0.1.0-preview.2.nupkg"), "package");
            string Blob(string file, string body)
            {
                var bytes = Encoding.UTF8.GetBytes(body);
                File.WriteAllBytes(Path.Combine(root.FullName, file), bytes);
                return "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes));
            }
            var layer = Blob("layer", "layer");
            var details = JsonSerializer.Serialize(new
            {
                os = "linux", architecture = "amd64", config = new { }, rootfs = new { type = "layers", diff_ids = new[] { layer } }
            });
            var image = Blob("config", details);
            var manifest = Blob("manifest", JsonSerializer.Serialize(new
            {
                schemaVersion = 2, mediaType = "application/vnd.oci.image.manifest.v1+json",
                config = new { digest = image, size = details.Length, mediaType = "application/vnd.oci.image.config.v1+json" },
                layers = new[] { new { digest = layer, size = 5, mediaType = "application/vnd.oci.image.layer.v1.tar" } }
            }));
            var tool = Path.Combine(root.FullName, "regctl");
            File.WriteAllText(tool, $$"""
                #!/bin/sh
                set -eu
                cd "$(dirname "$0")"
                config=$(cat)
                case "$3" in
                  orders.azurecr.io/team/*) echo "$config" | grep -q 'fixture-only' ;;
                  docker.io/library/*) echo "$config" | grep -q '"pass":""' ;;
                  *) exit 2 ;;
                esac
                case "$1 $2 ${4:-}" in
                  "manifest get --format") cat manifest ;;
                  "blob get {{image}}") cat config ;;
                  "blob get {{layer}}") cat layer ;;
                  *) exit 3 ;;
                esac
                """);
            File.SetUnixFileMode(tool, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            Environment.SetEnvironmentVariable("PATH", root.FullName + ":" + path);
            var input = new RegisterCloudBase("Backend", "orders.azurecr.io/team/api@" + manifest, registry.Id);
            Task<HttpResponseMessage> Register(RegisterCloudBase pin) => client.PostAsJsonAsync(api + "/registry", pin);
            Check((await client.PostAsJsonAsync(api, new BaseImageInput("API", input.Reference, ["linux/amd64"]))).StatusCode == HttpStatusCode.BadRequest);
            Check((await client.PostAsJsonAsync($"/api/w/{other}/bases/registry", input)).StatusCode == HttpStatusCode.BadRequest);
            foreach (var invalid in new[] { "other.azurecr.io/team/api@" + manifest, "orders.azurecr.io/teams/api@" + manifest,
                         "orders.azurecr.io/team/api:latest", "orders.azurecr.io/team/api@sha256:" + new string('b', 64) })
                Check((await Register(input with { Reference = invalid })).StatusCode == HttpStatusCode.BadRequest);
            Check((await Register(input with { RegistryId = Guid.Empty })).StatusCode == HttpStatusCode.BadRequest);
            var hub = (await (await Register(new("Hub", "docker.io/library/demo@" + manifest, Guid.Empty)))
                .Content.ReadFromJsonAsync<BaseImageEntry>())!;
            var registered = await Register(input);
            registered.EnsureSuccessStatusCode();
            var entry = (await registered.Content.ReadFromJsonAsync<BaseImageEntry>())!;
            Check(entry.Reference == input.Reference && entry.Platforms.SequenceEqual(["linux/amd64"]));
            Check((await (await Register(input)).Content.ReadFromJsonAsync<BaseImageEntry>())!.Id == entry.Id);
            var host = new DesignedHost("api", "API", entry.Reference, new("orders.api", "default", "baked", "profile-desired.json"),
                "app/profile", "app/profile", ["Orders"], Guid.Empty, []);
            Open().SaveDefinition(null, new("Orders", "linux/amd64", host, "package.json"));
            var second = new ManualImageInput("portal", "linux/amd64", false, hub.Id, Guid.Empty, null, "{}", null, null);
            var edition = Open().Create(new("Orders", "linux/amd64", true, entry.Id, ImageName: "api", AdditionalImages: [second]));
            var build = new StudioBuild(Guid.NewGuid(), Open().HostedBuildEdition(edition.Id), DateTimeOffset.UtcNow, BuildStatus.Queued);
            var archive = Path.Combine(root.FullName, "input.zip");
            var staged = await Open().StageHostedInputAsync(build, null, archive, default);
            Check(staged.Targets["api"].BaseImage == input.Reference && staged.Targets["api"].BasePlatformDigest == manifest);
            Check(staged.Targets["portal"].BaseImage == hub.Reference);
            using (var zip = ZipFile.OpenRead(archive))
            {
                Check(zip.GetEntry("bases/api/blobs/sha256/" + layer[7..])?.Length == 5);
                using var reader = new StreamReader(zip.GetEntry("recipe.json")!.Open());
                using var recipe = JsonDocument.Parse(await reader.ReadToEndAsync());
                var targets = recipe.RootElement.GetProperty("targets");
                Check(targets[0].GetProperty("baseLayout").GetString() == "bases/api");
                Check(targets[1].GetProperty("baseLayout").GetString() == "bases/portal");
            }
            var raw = Encoding.UTF8.GetString(File.ReadAllBytes(archive));
            Check(!raw.Contains("fixture-only") && !raw.Contains(registry.Id.ToString()));
            File.Delete(archive);
            Blob("layer", "wrong");
            await RejectBuild();
            Blob("layer", "layer");
            store.Change(registry.Id, null);
            await RejectBuild();
            Open().ArchiveBase(entry.Id, true);
            try { Open().HostedBuildEdition(edition.Id); Check(false); } catch (ArgumentException) { }
            foreach (var triggers in new[] { "OnBuild", "onbuild" })
            {
                using var unsafeConfig = JsonDocument.Parse(details.Replace("\"config\":{}", $"\"config\":{{\"{triggers}\":[\"RUN example\"]}}"));
                try { RegistryBasePull.ValidateConfig(unsafeConfig.RootElement, 1); Check(false); }
                catch (ArgumentException) { }
            }
            using var arm = JsonDocument.Parse(details.Replace("amd64", "arm64"));
            try { RegistryBasePull.ValidateConfig(arm.RootElement, 1); Check(false); }
            catch (ArgumentException) { }
            Console.WriteLine("Passed hosted Hub and ACR registration, workspace isolation, offline staging, damaged layer and revoked access checks.");

            async Task RejectBuild()
            {
                try { await Open().StageHostedInputAsync(build, null, archive, default); Check(false); }
                catch (ArgumentException) { Check(!File.Exists(archive)); }
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("PATH", path);
            root.Delete(true);
        }
    }

    private static void Check(bool success, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0)
    {
        if (!success) throw new InvalidOperationException($"Unexpected registry base result at {line}.");
    }
}
