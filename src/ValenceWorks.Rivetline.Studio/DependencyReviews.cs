using System.Text.Json;
using System.Xml.Linq;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record SourceRule(Guid SourceId, string Pattern);
internal sealed record DependencyRequest(Guid BaseId, string Platform, Guid SourceId, IReadOnlyList<PackageSelection> Packages,
    string TargetFramework = "net10.0", bool ForApplication = false);
internal sealed record DependencySearch(DependencyRequest Request, Guid[] AdditionalSourceIds);
internal sealed class DependencyResolutionException(string message, bool canSearch) : ArgumentException(message)
{
    internal bool CanSearch { get; } = canSearch;
}
// SourceId is null for a package that is already part of the application.
internal sealed record ReviewedPackage(string Id, string Version, string Sha512, Guid? SourceId, string SourceName, bool Direct,
    IReadOnlyDictionary<string, string> Dependencies)
{
    internal string FileName => new PackageSelection(Id, Version).FileName;
}
internal sealed record DependencyReview(Guid Id, DependencyRequest Request, IReadOnlyList<ReviewedPackage> Packages, JsonElement NuGetLock);

internal sealed partial class Workspace
{
    internal IReadOnlyList<SourceRule> SourceRules() => File.Exists(SourceRulesPath)
        ? Read<SourceRule[]>(SourceRulesPath) : [];

    internal IReadOnlyList<SourceRule> SaveSourceRules(SourceRule[] rules)
    {
        if (rules.Length > 100 || rules.Any(rule => rule is null))
            throw new ArgumentException("Use at most 100 package source rules.");
        var normalized = rules.Select(rule => new SourceRule(rule.SourceId, rule.Pattern?.Trim() ?? "")).ToArray();
        if (normalized.Any(rule => !ValidPattern(rule.Pattern)) ||
            normalized.Select(rule => rule.Pattern).Distinct(StringComparer.OrdinalIgnoreCase).Count() != normalized.Length)
            throw new ArgumentException("Assign each package ID or prefix to one source. Use patterns like Contoso.Contracts, Contoso.*, or *.");
        lock (edits)
        {
            if (normalized.Any(rule => GetSource(rule.SourceId).Archived))
                throw new ArgumentException("Choose active package sources for dependency resolution.");
            Write(SourceRulesPath, normalized);
        }
        return normalized;
    }

    internal DependencyReview GetDependencyReview(Guid id) => Read<DependencyReview>(Path.Combine(ReviewDirectory(id), "review.json"));

    internal async Task<DependencyReview> ReviewDependenciesAsync(DependencyRequest request, CancellationToken token,
        Guid[]? additionalSourceIds = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (additionalSourceIds is { Length: > 100 } || additionalSourceIds?.Contains(Guid.Empty) == true)
            throw new ArgumentException("Choose up to 100 workspace sources to search.");
        var image = GetBase(request.BaseId);
        if (image.Archived || !image.Platforms.Contains(request.Platform))
            throw new ArgumentException("Choose an active base image that supports this target platform.");
        var primary = GetSource(request.SourceId);
        ValidatePackageSelection(request.Packages);
        if (primary.Archived)
            throw new ArgumentException("Restore the selected package source before resolving dependencies.");

        var rules = SourceRules().ToList();
        var roots = request.Packages.ToDictionary(package => package.Id, package => (string?)package.Version, StringComparer.OrdinalIgnoreCase);
        foreach (var id in roots.Keys)
        {
            var rule = MatchingRule(rules, id);
            if (rule is not null && rule.Pattern != "*" && rule.SourceId != primary.Id)
                throw new ArgumentException($"The package source rule for {id} points to a different source. Update the rule or select the package there.");
            if (!rules.Any(rule => rule.Pattern.Equals(id, StringComparison.OrdinalIgnoreCase)))
                rules.Add(new SourceRule(primary.Id, id));
        }

        // An explicit search can fill gaps for this review only. Workspace rules (including
        // a catch-all) and the exact root pins always take precedence.
        Guid[] search = additionalSourceIds is null || rules.Any(rule => rule.Pattern == "*")
            ? [] : additionalSourceIds.Prepend(primary.Id).Distinct().ToArray();
        var sources = rules.Select(rule => rule.SourceId).Concat(search).Distinct().Select(GetSource).ToArray();
        if (sources.Any(source => source.Archived))
            throw new ArgumentException("A trusted dependency source is in Trash. Restore it or update the package source rules.");
        foreach (var source in sources.Where(source => source.Kind == FeedKind.NuGet))
            CheckHostedFeed(source);

        var pins = request.ForApplication ? ApplicationPins(request) : null;
        if (pins is not null)
        {
            // The image already contains these archives, so another feed must not supply them.
            // A pinned package that is requested directly still comes from the selected source.
            var supplied = pins.Packages.Keys.Where(id => !roots.ContainsKey(id)).ToHashSet(StringComparer.OrdinalIgnoreCase);
            rules.RemoveAll(rule => supplied.Contains(rule.Pattern));
            rules.AddRange(supplied.Select(id => new SourceRule(pins.Source.Id, id)));
            sources = [.. sources, pins.Source];
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(110));
        var reviewId = Guid.NewGuid();
        var destination = ReviewDirectory(reviewId);
        var staging = destination + ".pending";
        var scratch = Directory.CreateTempSubdirectory("rivetline-restore-").FullName;
        try
        {
            var locations = sources.ToDictionary(source => source.Id, source => source == pins?.Source
                ? pins.Feed : RestoreLocation(source, scratch));
            if (locations.Values.Distinct(StringComparer.Ordinal).Count() != locations.Count)
                throw new ArgumentException("Each trusted source must point to a different feed or folder.");
            var config = Path.Combine(scratch, "NuGet.Config");
            var target = new TargetRecipe("dependency review", request.Platform, image.Reference, ".",
                Packages: roots, AllowPrerelease: true, NuGetConfig: config, TargetFramework: request.TargetFramework);
            var (packages, nuGetLock, cache, resolvedRules) = await RestoreForReviewAsync(target, scratch, sources,
                locations, rules, search, pins?.Versions, deadline.Token);
            var dependencies = nuGetLock.GetProperty("dependencies").EnumerateObject().Single().Value.EnumerateObject()
                .ToDictionary(item => item.Name, item => item.Value, StringComparer.OrdinalIgnoreCase);
            var feed = Directory.CreateDirectory(Path.Combine(staging, "feed")).FullName;
            var reviewed = new List<ReviewedPackage>();
            // NuGet resolved against the pins but reports only what it adds to them.
            var used = pins?.Packages.Values.Where(pin => dependencies.ContainsKey(pin.Id) && !roots.ContainsKey(pin.Id)) ?? [];
            foreach (var package in packages.Concat(used))
            {
                deadline.Token.ThrowIfCancellationRequested();
                var versionDirectory = Path.Combine(cache, package.Id.ToLowerInvariant(), package.Version.ToLowerInvariant());
                var expected = MatchingRule(resolvedRules, package.Id)
                    ?? throw new FeedConnectionException($"No trusted source is configured for {package.Id}.");
                using var metadata = JsonDocument.Parse(await File.ReadAllTextAsync(
                    Path.Combine(versionDirectory, ".nupkg.metadata"), deadline.Token));
                if (!metadata.RootElement.TryGetProperty("source", out var actual)
                    || actual.GetString() != locations[expected.SourceId])
                    throw new FeedConnectionException($"NuGet could not verify the trusted source for {package.Id}.");
                var node = dependencies[package.Id];
                var edges = node.TryGetProperty("dependencies", out var children)
                    ? children.Deserialize<Dictionary<string, string>>(Json)! : new Dictionary<string, string>();
                var entry = new ReviewedPackage(package.Id, package.Version, package.Sha512,
                    expected.SourceId == pins?.Source.Id ? null : expected.SourceId,
                    sources.Single(source => source.Id == expected.SourceId).Name, roots.ContainsKey(package.Id), edges);
                File.Copy(Path.Combine(versionDirectory, entry.FileName), Path.Combine(feed, entry.FileName));
                reviewed.Add(entry);
            }
            var result = new DependencyReview(reviewId, request, reviewed, nuGetLock);
            Write(Path.Combine(staging, "review.json"), result);
            Directory.Move(staging, destination);
            return result;
        }
        catch (BuildInputException error)
        {
            throw new ArgumentException(error.Message);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new FeedConnectionException("Package resolution timed out. Check that the trusted sources are reachable and try again.");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException)
        {
            throw new FeedConnectionException("Studio could not read the resolved packages or verify their sources. Check the feeds and try again.");
        }
        finally
        {
            DistributionFiles.TryCleanup(() => Directory.Delete(scratch, recursive: true));
            if (Directory.Exists(staging))
                DistributionFiles.TryCleanup(() => Directory.Delete(staging, recursive: true));
        }
    }

    private sealed record PinnedPackages(PackageSourceEntry Source, string Feed, IReadOnlyDictionary<string, PackageArchive> Packages)
    {
        internal IReadOnlyDictionary<string, string> Versions { get; } =
            Packages.ToDictionary(pair => pair.Key, pair => pair.Value.Version, StringComparer.OrdinalIgnoreCase);
    }

    private PinnedPackages? ApplicationPins(DependencyRequest request)
    {
        if (request.Platform != PrimaryRecipe.Platform || request.TargetFramework != PrimaryRecipe.TargetFramework)
            throw new ArgumentException($"Review packages for the platform and target framework of {App.Name}.");
        var (_, _, feed, staged) = DiscoveryInputs(App.Primary);
        return staged.Length == 0 ? null : new(new PackageSourceEntry(Guid.NewGuid(), App.Name), Path.Combine(pilot, feed),
            staged.ToDictionary(package => package.Id, StringComparer.OrdinalIgnoreCase));
    }

    private async Task<(IReadOnlyList<PackageArchive>, JsonElement, string, IReadOnlyList<SourceRule>)> RestoreForReviewAsync(
        TargetRecipe target, string scratch, PackageSourceEntry[] sources, Dictionary<Guid, string> locations,
        IReadOnlyList<SourceRule> rules, Guid[] search, IReadOnlyDictionary<string, string>? pinned, CancellationToken token)
    {
        var retries = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            // Give NuGet one source per ID. Racing feeds could select different bytes on every run.
            var effective = new List<SourceRule>(rules);
            if (search.Length > 0)
                effective.Add(new SourceRule(search[0], "*"));
            foreach (var (id, index) in retries)
                effective.Add(new SourceRule(search[index], id));
            var active = effective.Select(rule => rule.SourceId).ToHashSet();
            WriteRestoreConfig(target.NuGetConfig!, sources.Where(source => active.Contains(source.Id)), locations, effective);
            try
            {
                var (packages, nuGetLock, cache) = await PackageInputs.RestoreAsync(target, null, scratch, scratch, token, pinned);
                return (packages, nuGetLock, cache, effective);
            }
            catch (CommandFailure failure)
            {
                var issues = RestoreIssues(scratch);
                var missing = issues.Where(issue => issue.Code is "NU1100" or "NU1101" or "NU1102")
                    .Select(issue => issue.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
                // Never send a pinned or explicitly mapped ID to another feed, even if it is missing.
                var canSearch = missing.Length > 0 && missing.All(id => MatchingRule(rules, id) is null);
                if (!canSearch || missing.Any(id => retries.GetValueOrDefault(id) + 1 >= search.Length))
                    throw new DependencyResolutionException(RestoreDiagnostic(failure, issues.Select(issue => issue.Id),
                        canSearch, search.Length > 0), canSearch);

                // Each missing ID advances at most once per source, under the same restore deadline.
                foreach (var id in missing)
                    retries[id] = retries.GetValueOrDefault(id) + 1;

                // Re-evaluate the graph without importing generated targets or reusing a failed lock.
                // Keep downloaded archives in this isolated request. Their origin is verified above.
                Directory.Delete(Path.Combine(scratch, "obj"), recursive: true);
                File.Delete(Path.Combine(scratch, "packages.lock.json"));
            }
        }
    }

    private string RestoreLocation(PackageSourceEntry source, string scratch)
    {
        if (source.Kind == FeedKind.NuGet)
            return source.Location!;
        if (source.Kind == FeedKind.Offline && !source.BuiltIn && source.DeletedPackages is null)
            return Directory.CreateDirectory(FeedDirectory(source.Id)).FullName;
        if (source.BuiltIn)
            return sample;

        // Snapshot checked folder contents or an upload feed with deleted versions excluded.
        var location = Directory.CreateDirectory(Path.Combine(scratch, source.Id.ToString("N"))).FullName;
        foreach (var (package, path) in LocalArchives(source))
        {
            if (PackageInTrash(source, package))
                continue;
            var output = Path.Combine(location, package.FileName);
            if (!File.Exists(output))
                File.Copy(path, output);
            else
                throw new FeedConnectionException($"The mounted source contains multiple archives for {package.Id} {package.Version}.");
        }
        return location;
    }

    private void WriteRestoreConfig(string path, IEnumerable<PackageSourceEntry> sources,
        IReadOnlyDictionary<Guid, string> locations, IReadOnlyList<SourceRule> rules)
    {
        static string Key(Guid id) => $"feed-{id:N}";
        var settings = new XElement("packageSources", new XElement("clear"));
        var mapping = new XElement("packageSourceMapping", new XElement("clear"));
        var credentials = new XElement("packageSourceCredentials");
        foreach (var source in sources)
        {
            var key = Key(source.Id);
            var location = locations[source.Id];
            var feed = new XElement("add", new XAttribute("key", key), new XAttribute("value", location));
            if (source.Kind == FeedKind.NuGet)
            {
                feed.SetAttributeValue("protocolVersion", source.Protocol);
                if (location.StartsWith("http://", StringComparison.Ordinal))
                    feed.SetAttributeValue("allowInsecureConnections", true);
            }
            settings.Add(feed);
            mapping.Add(new XElement("packageSource", new XAttribute("key", key), rules.Where(rule => rule.SourceId == source.Id)
                .Select(rule => new XElement("package", new XAttribute("pattern", rule.Pattern)))));
            if (Credentials(source) is { } secret)
                credentials.Add(new XElement(key,
                    new XElement("add", new XAttribute("key", "Username"), new XAttribute("value", secret.Username)),
                    new XElement("add", new XAttribute("key", "ClearTextPassword"), new XAttribute("value", secret.Secret)),
                    new XElement("add", new XAttribute("key", "ValidAuthenticationTypes"), new XAttribute("value", "basic"))));
        }
        // This config lives in a private temporary directory and never enters a review, image, or bundle.
        new XElement("configuration", settings, mapping, credentials).Save(path);
    }

    // Take package identities from NuGet's structured logs, never messages or URLs.
    private static IReadOnlyList<(string Id, string Code)> RestoreIssues(string scratch)
    {
        var issues = new List<(string, string)>();
        try
        {
            using var assets = JsonDocument.Parse(File.ReadAllText(Path.Combine(scratch, "obj", "project.assets.json")));
            if (assets.RootElement.TryGetProperty("logs", out var logs))
                foreach (var log in logs.EnumerateArray())
                    if (log.TryGetProperty("libraryId", out var library) && library.GetString() is { } id &&
                        PackageIdentity.IsMatch(id) && log.TryGetProperty("code", out var code))
                        issues.Add((id, code.GetString() ?? ""));
        }
        catch (Exception error) when (error is IOException or JsonException) { }
        return issues;
    }

    private static string RestoreDiagnostic(CommandFailure failure, IEnumerable<string> ids, bool canSearch, bool searched)
    {
        var explanation = failure.Diagnostic switch
        {
            _ when canSearch && searched => "The selected feeds could not supply all required package versions.",
            _ when canSearch => "Some dependencies have no source rule.",
            var codes when codes.Contains("NU1100") || codes.Contains("NU1101") || codes.Contains("NU1102") =>
                "A required package or version is unavailable from its trusted source. Check the source rules.",
            var codes when codes.Contains("NU1107") || codes.Contains("NU1605") || codes.Contains("NU1608") =>
                "Package version constraints conflict. Choose compatible root package versions.",
            var codes when codes.Contains("NU1109") =>
                "The image has an older version than a selected package needs, so they conflict. Choose a compatible package version.",
            var codes when codes.Contains("NU1202") => "A package is incompatible with the selected target framework.",
            _ => "NuGet could not resolve the packages. Check the trusted feed connections and credentials."
        };

        var identities = ids.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var more = identities.Length > 5 ? $" and {identities.Length - 5} more" : "";
        var details = identities.Length == 0 ? "" : $" Packages: {string.Join(", ", identities.Take(5))}{more}.";
        var codesText = failure.Diagnostic.Length == 0 ? "" : $" ({failure.Diagnostic})";
        return explanation + details + codesText;
    }

    private static bool ValidPattern(string pattern) => pattern.EndsWith('*')
        ? pattern.Length == 1 || PackageIdentity.IsMatch(pattern[..^1]) : PackageIdentity.IsMatch(pattern);

    private static SourceRule? MatchingRule(IEnumerable<SourceRule> rules, string id) => rules
        .Where(rule => rule.Pattern.EndsWith('*')
            ? id.StartsWith(rule.Pattern[..^1], StringComparison.OrdinalIgnoreCase)
            : id.Equals(rule.Pattern, StringComparison.OrdinalIgnoreCase))
        .OrderBy(rule => rule.Pattern.EndsWith('*')).ThenByDescending(rule => rule.Pattern.Length).FirstOrDefault();

    private string SourceRulesPath => Path.Combine(root, "dependency-source-rules.json");
    private string ReviewDirectory(Guid id) => Path.Combine(root, "dependency-reviews", $"{id:N}");

    private static void ValidatePackageSelection(IReadOnlyList<PackageSelection>? packages)
    {
        if (packages is not { Count: > 0 } || packages.Any(package => package is null || !IsExactPackage(package))
            || packages.Select(package => package.Id).Distinct(StringComparer.OrdinalIgnoreCase).Count() != packages.Count)
            throw new ArgumentException("Choose at least one package and one exact version per package ID.");
    }

    private static bool ReviewMatches(DependencyReview review, Guid baseId, Guid sourceId, string platform, IReadOnlyList<PackageSelection> packages)
        => review.Request.BaseId == baseId && review.Request.SourceId == sourceId && review.Request.Platform == platform
           && review.Request.Packages.Count == packages.Count && review.Request.Packages.All(expected =>
               packages.Any(package => SamePackage(expected, package)));
}
