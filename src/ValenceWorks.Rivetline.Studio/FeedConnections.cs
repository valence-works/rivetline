using System.IO.Enumeration;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using Microsoft.AspNetCore.DataProtection;
using NuGet.Common;
using NuGet.Configuration;
using NuGet.Protocol;
using NuGet.Protocol.Core.Types;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record FeedCredentials(string Username, string Secret)
{
    public string? BoundFeed { get; init; }
}
internal sealed record PackageInventory(int Packages, int Versions, int Prereleases, bool HasMatchingPrereleases, MountedFolder? Folder);
internal sealed record PackagePage(IReadOnlyList<PackageSelection> Packages, int? NextOffset = null, PackageInventory? Inventory = null);
internal sealed class FeedConnectionException(string message) : ArgumentException(message);

internal interface IFeedSecrets
{
    FeedCredentials Read(Guid id);
    void Save(Guid id, FeedCredentials credentials);
    void Remove(Guid id);
    bool Exists(Guid id);
}

internal sealed class FeedSecrets(string root, IDataProtectionProvider protection, string purpose = "NuGet feed credential v1") : IFeedSecrets
{
    internal FeedSecrets ForGit() => new(Path.Combine(root, "git"), protection, "Git repository credential v1");

    public FeedCredentials Read(Guid id)
    {
        try
        {
            return JsonSerializer.Deserialize<FeedCredentials>(Protector(id).Unprotect(File.ReadAllText(SecretPath(id))))!;
        }
        catch (Exception error) when (error is IOException or CryptographicException or JsonException)
        {
            throw new FeedConnectionException("Saved feed credentials are unavailable. Update the credentials for this source.");
        }
    }

    public void Save(Guid id, FeedCredentials credentials)
    {
        var path = SecretPath(id);
        Directory.CreateDirectory(root);
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, Protector(id).Protect(JsonSerializer.Serialize(credentials)));
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(temporary, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    public void Remove(Guid id) => File.Delete(SecretPath(id));
    public bool Exists(Guid id) => File.Exists(SecretPath(id));
    internal void StageTrashDelete(Guid id, string operation) =>
        File.Move(SecretPath(id), TrashPath(id, operation));

    internal void FinishTrashDelete(Guid id, string operation, bool committed)
    {
        var path = TrashPath(id, operation);
        if (committed)
            File.Delete(path);
        else if (File.Exists(path))
            File.Move(path, SecretPath(id));
    }

    private string TrashPath(Guid id, string operation) => SecretPath(id) + "." + operation + ".purge";
    private IDataProtector Protector(Guid id) => protection.CreateProtector(purpose, id.ToString("N"));
    private string SecretPath(Guid id) => Path.Combine(root, $"{id:N}.secret");
}

internal sealed class RemoteNuGet(Func<HttpClientHandler>? createIndexHandler = null)
{
    private static readonly NuGet.Common.ILogger ProtocolLog = NullLogger.Instance;

    internal Task CheckAsync(PackageSourceEntry source, FeedCredentials? credentials, CancellationToken token) =>
        RunAsync(source, credentials, async (repository, deadline) =>
        {
            if (source.Protocol == 3)
            {
                // Check the address with the supplied credentials, rather than a cached service index.
                var address = new Uri(source.Location!);
                using var handler = createIndexHandler?.Invoke() ?? new HttpClientHandler();
                var managed = ManagedFeed.Supports(source.Location!);
                handler.AllowAutoRedirect = !managed;
                if (credentials is not null)
                {
                    var auth = new CredentialCache();
                    auth.Add(new Uri(address.GetLeftPart(UriPartial.Authority) + "/"), "Basic",
                        new NetworkCredential(credentials.Username, credentials.Secret));
                    handler.Credentials = auth;
                }
                using var client = new HttpClient(handler);
                if (credentials is not null && managed)
                {
                    var authBytes = System.Text.Encoding.UTF8.GetBytes($"{credentials.Username}:{credentials.Secret}");
                    client.DefaultRequestHeaders.Authorization = new("Basic", Convert.ToBase64String(authBytes));
                }
                using var response = await client.GetAsync(address, HttpCompletionOption.ResponseHeadersRead, deadline);
                if (managed && response.StatusCode is (HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden))
                    throw new FeedConnectionException("Access denied. Check the feed URL, username and package read permission.");
                response.EnsureSuccessStatusCode();
                await using var stream = await response.Content.ReadAsStreamAsync(deadline);
                using var index = await JsonDocument.ParseAsync(stream, cancellationToken: deadline);
                if (index.RootElement.ValueKind != JsonValueKind.Object
                    || !index.RootElement.TryGetProperty("resources", out var resources)
                    || resources.ValueKind != JsonValueKind.Array)
                    throw new FeedConnectionException("The URL did not provide a NuGet v3 service index. Check the URL and protocol.");
            }
            else
            {
                var search = await repository.GetResourceAsync<PackageSearchResource>(deadline)
                    ?? throw new FeedConnectionException("This URL does not expose a NuGet v2 search endpoint.");
                await search.SearchAsync("NuGet", new SearchFilter(includePrerelease: false), 0, 1, ProtocolLog, deadline);
            }
            return true;
        }, token);

    internal async Task<string[]> SearchAsync(PackageSourceEntry source, FeedCredentials? credentials, string query, bool prerelease,
        CancellationToken token)
    {
        var page = await BrowseAsync(source, credentials, query, prerelease, 0, 30, wildcard: false, token);
        return page.Packages.Select(item => item.Id).ToArray();
    }

    internal Task<PackagePage> BrowseAsync(PackageSourceEntry source, FeedCredentials? credentials, string query, bool prerelease,
        int offset, int pageSize, bool wildcard, CancellationToken token) => RunAsync(source, credentials, async (repository, deadline) =>
    {
        var search = await repository.GetResourceAsync<PackageSearchResource>(deadline)
            ?? throw new FeedConnectionException("This feed does not offer a package list. Use Find exact ID to choose a package.");
        // NuGet servers define their own search syntax. Use a literal term to find candidates and match the glob in Studio.
        var term = wildcard ? query.Split('*', '?').Select(part => part.Trim('.', '-', '_'))
            .OrderByDescending(part => part.Length).First() : query;
        if (source.Protocol == 3)
            term = Uri.EscapeDataString(term);
        var filter = new SearchFilter(prerelease);
        var matches = new List<PackageSelection>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var batchSize = wildcard ? 40 : pageSize + 1;
        for (var batch = 0; batch < (wildcard ? 8 : 1); batch++)
        {
            var results = (await search.SearchAsync(term, filter, offset, batchSize, ProtocolLog, deadline)).ToArray();
            foreach (var item in results)
            {
                var identity = item.Identity;
                if ((!wildcard || FileSystemName.MatchesSimpleExpression(query, identity.Id)) && seen.Add(identity.Id))
                {
                    if (matches.Count == pageSize)
                        return new PackagePage(matches, offset);
                    matches.Add(new PackageSelection(identity.Id, identity.Version.ToNormalizedString()));
                }
                offset++;
            }
            if (results.Length < batchSize)
                return new PackagePage(matches);
        }
        return new PackagePage(matches, offset);
    }, token);

    internal Task<PackageSelection[]> VersionsAsync(PackageSourceEntry source, FeedCredentials? credentials,
        string package, bool prerelease, CancellationToken token) =>
        RunAsync(source, credentials, async (repository, deadline) =>
        {
            using var cache = new SourceCacheContext { NoCache = true };
            var resource = await repository.GetResourceAsync<FindPackageByIdResource>(deadline)
                ?? throw new FeedConnectionException("This feed does not advertise package version lookup.");
            var versions = await resource.GetAllVersionsAsync(package, cache, ProtocolLog, deadline);
            return versions.Where(version => prerelease || !version.IsPrerelease)
                .OrderByDescending(version => version, VersionComparer.VersionRelease)
                .Select(version => new PackageSelection(package, version.ToNormalizedString())).ToArray();
        }, token);

    internal Task<bool> CopyAsync(PackageSourceEntry source, FeedCredentials? credentials, PackageSelection package,
        Stream destination, CancellationToken token) =>
        RunAsync(source, credentials, async (repository, deadline) =>
        {
            using var cache = new SourceCacheContext { NoCache = true, DirectDownload = true };
            var resource = await repository.GetResourceAsync<FindPackageByIdResource>(deadline)
                ?? throw new FeedConnectionException("This feed does not advertise package downloads.");
            return await resource.CopyNupkgToStreamAsync(package.Id, NuGetVersion.Parse(package.Version), destination,
                cache, ProtocolLog, deadline);
        }, token, timeoutSeconds: 100);

    private static async Task<T> RunAsync<T>(PackageSourceEntry source, FeedCredentials? credentials,
        Func<SourceRepository, CancellationToken, Task<T>> operation, CancellationToken token, int timeoutSeconds = 18)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(timeoutSeconds));
        var feed = new PackageSource(source.Location!)
        {
            ProtocolVersion = source.Protocol,
            AllowInsecureConnections = source.Location!.StartsWith("http://", StringComparison.Ordinal)
        };
        if (credentials is not null)
            feed.Credentials = new PackageSourceCredential(feed.Source, credentials.Username, credentials.Secret, true, "basic");
        try
        {
            return await operation(Repository.Factory.GetCoreV3(feed), deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FeedConnectionException("The NuGet feed did not respond in time. Check its address and try again.");
        }
        catch (Exception error) when (error is FatalProtocolException or HttpRequestException or IOException or XmlException or JsonException)
        {
            // Protocol diagnostics can include server responses and private endpoints.
            throw new FeedConnectionException("Could not read the NuGet feed. Check the URL, protocol, and access credentials.");
        }
    }
}

internal sealed partial class Workspace
{
    internal async Task<PackageSourceEntry> UpdateCredentialsAsync(Guid id, FeedCredentials credentials, CancellationToken token)
    {
        var source = GetSource(id);
        if (source.Kind != FeedKind.NuGet)
            throw new FeedConnectionException("Credentials apply to a remote NuGet feed.");
        ArgumentNullException.ThrowIfNull(credentials);
        source = source with { Location = ValidateRemote(source.Location, source.Protocol, credentials), Authenticated = true };
        CheckHostedFeed(source);
        await remote.CheckAsync(source, credentials, token);
        lock (edits)
        {
            var current = GetSource(id);
            if (current.Location != source.Location || current.Archived)
                throw new FeedConnectionException("This feed changed. Reload the page before updating its credentials.");
            source = current with { Authenticated = true };
            secrets.Save(source.Id, BindCredentials(source, credentials));
            Write(SourcePath(source.Id), source);
            return source;
        }
    }

    internal Task<string[]> SearchAsync(Guid id, string query, bool prerelease, CancellationToken token)
    {
        var source = GetSource(id);
        query = query.Trim();
        if (query.Length is < 1 or > 100)
            throw new FeedConnectionException("Enter a package name to search.");
        return source.Kind == FeedKind.NuGet
            ? remote.SearchAsync(source, Credentials(source), query, prerelease, token)
            : Task.FromResult(Packages(id).Where(item => item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)
                && (prerelease || !NuGetVersion.Parse(item.Version).IsPrerelease))
                .Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Take(30).ToArray());
    }

    internal Task<PackagePage> BrowseAsync(Guid id, string? query, bool prerelease, int offset, CancellationToken token)
    {
        const int pageSize = 20;
        var source = GetSource(id);
        query = query?.Trim() ?? "";
        if (query.Length > 100 || query.Any(char.IsControl) || offset is < 0 or > int.MaxValue - 320)
            throw new FeedConnectionException("Use a search of up to 100 characters and a valid page position.");
        if (query == "*")
            query = "";
        var wildcard = query.Contains('*') || query.Contains('?');
        if (source.Kind == FeedKind.NuGet)
            return remote.BrowseAsync(source, Credentials(source), query, prerelease, offset, pageSize, wildcard, token);

        var packages = Packages(id);
        var matches = packages.Where(item => wildcard ? FileSystemName.MatchesSimpleExpression(query, item.Id)
            : item.Id.Contains(query, StringComparison.OrdinalIgnoreCase)).ToArray();
        static bool IsPrerelease(PackageSelection item) => NuGetVersion.Parse(item.Version).IsPrerelease;
        var page = matches.Where(item => prerelease || !IsPrerelease(item))
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .OrderBy(versions => versions.Key, StringComparer.OrdinalIgnoreCase)
            .Skip(offset).Take(pageSize + 1)
            .Select(versions => versions.MaxBy(item => NuGetVersion.Parse(item.Version), VersionComparer.VersionRelease)!).ToArray();
        var inventory = new PackageInventory(packages.Select(item => item.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count(),
            packages.Count, packages.Count(IsPrerelease), matches.Any(IsPrerelease),
            source.Kind == FeedKind.Folder ? DescribeFolder(ValidateFolderLocation(source.Location)) : null);
        return Task.FromResult(new PackagePage(page.Take(pageSize).ToArray(), page.Length > pageSize ? offset + pageSize : null, inventory));
    }

    internal Task<PackageSelection[]> VersionsAsync(Guid id, string package, bool prerelease, CancellationToken token)
    {
        var source = GetSource(id);
        package = package.Trim();
        if (!PackageIdentity.IsMatch(package))
            throw new FeedConnectionException("Enter the exact NuGet package ID.");
        return source.Kind == FeedKind.NuGet
            ? remote.VersionsAsync(source, Credentials(source), package, prerelease, token)
            : Task.FromResult(Packages(id).Where(item => item.Id.Equals(package, StringComparison.OrdinalIgnoreCase)
                && (prerelease || !NuGetVersion.Parse(item.Version).IsPrerelease))
                .OrderByDescending(item => NuGetVersion.Parse(item.Version), VersionComparer.VersionRelease).ToArray());
    }

    private FeedCredentials? Credentials(PackageSourceEntry source)
    {
        if (source.Kind == FeedKind.NuGet)
            CheckHostedFeed(source);
        if (!source.Authenticated) return null;
        var credential = secrets.Read(source.Id);
        if (hostedWorkspace && credential.BoundFeed != source.Location &&
            (credential.BoundFeed is not null || !approvedFeedEndpoints.Contains(source.Location!)))
            throw new FeedConnectionException("Reconnect this feed with credentials for its current address.");
        return credential;
    }

    private static string ValidateRemote(string? location, int protocol, FeedCredentials? credentials)
    {
        if (location is not { Length: <= 2048 } || !Uri.TryCreate(location, UriKind.Absolute, out var address)
            || address.Scheme is not ("http" or "https") || address.Host.Length == 0
            || address.UserInfo.Length != 0 || address.Fragment.Length != 0 || address.Query.Length != 0
            || protocol is not (2 or 3))
            throw new FeedConnectionException("Enter an HTTP or HTTPS NuGet v2 or v3 source URL without credentials or query parameters.");
        if (credentials is not null && (address.Scheme != "https"
            || string.IsNullOrWhiteSpace(credentials.Username) || string.IsNullOrWhiteSpace(credentials.Secret)
            || credentials.Username.Length > 255 || credentials.Secret.Length > 4096 ||
            credentials.Username.Contains(':') || credentials.Username.Any(char.IsControl) || credentials.Secret.Any(char.IsControl)))
            throw new FeedConnectionException("Authenticated feeds require HTTPS, a username, and a password or access token.");
        return address.AbsoluteUri;
    }

    private IEnumerable<(PackageSelection Package, string Path)> LocalArchives(PackageSourceEntry source)
    {
        if (source.Kind == FeedKind.NuGet)
            yield break;
        var directory = source.Kind == FeedKind.Folder ? ResolveFolder(source.Location) : FeedDirectory(source.Id);
        if (!Directory.Exists(directory))
            yield break;
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = source.Kind == FeedKind.Folder,
            IgnoreInaccessible = source.Kind != FeedKind.Folder,
            AttributesToSkip = FileAttributes.ReparsePoint,
            MatchCasing = MatchCasing.CaseInsensitive
        };
        foreach (var file in Directory.EnumerateFiles(directory, "*.nupkg", options))
        {
            PackageSelection selection;
            try
            {
                selection = ReadPackage(file);
            }
            catch (Exception error) when (error is InvalidDataException or XmlException)
            {
                continue;
            }
            yield return (selection, file);
        }
    }

    private async Task<string> AcquirePackageAsync(PackageSourceEntry source, PackageSelection package, CancellationToken token)
    {
        if (source.BuiltIn)
            return Path.Combine(sample, package.FileName);
        var cache = Path.Combine(FeedDirectory(source.Id), package.FileName);
        if (File.Exists(cache))
            return cache;
        if (source.Kind == FeedKind.Offline)
            throw new FeedConnectionException($"Package {package.Id} {package.Version} is missing from its upload source.");

        Directory.CreateDirectory(Path.GetDirectoryName(cache)!);
        var temporary = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (source.Kind == FeedKind.Folder)
            {
                var matches = LocalArchives(source).Where(item => SamePackage(item.Package, package)).Take(2).ToArray();
                if (matches.Length != 1)
                    throw new FeedConnectionException($"The mounted source must contain exactly one archive for {package.Id} {package.Version}.");
                File.Copy(matches[0].Path, temporary);
            }
            else
            {
                await using var destination = File.Create(temporary);
                if (!await remote.CopyAsync(source, Credentials(source), package, destination, token))
                    throw new FeedConnectionException($"The feed did not supply {package.Id} {package.Version}.");
            }

            try
            {
                if (!SamePackage(ReadPackage(temporary), package))
                    throw new FeedConnectionException($"The downloaded archive does not match {package.Id} {package.Version}.");
            }
            catch (Exception error) when (error is InvalidDataException or XmlException)
            {
                throw new FeedConnectionException($"The source returned an invalid package archive for {package.Id} {package.Version}.");
            }
            // Acquired packages become immutable inputs, just like uploaded archives.
            lock (edits)
            {
                if (!File.Exists(cache))
                    File.Move(temporary, cache);
                else if (HashPackage(cache) != HashPackage(temporary))
                    throw new FeedConnectionException($"The cached bytes for {package.Id} {package.Version} differ from this download.");
            }
            return cache;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static bool SamePackage(PackageSelection first, PackageSelection second) =>
        first.Id.Equals(second.Id, StringComparison.OrdinalIgnoreCase)
        && first.Version.Equals(second.Version, StringComparison.OrdinalIgnoreCase);
}
