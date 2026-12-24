using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record BaseImageInput(string Name, string Reference, string[] Platforms);
internal sealed record BaseImageEntry(Guid Id, string Name, string Reference, string[] Platforms, bool Archived = false, bool BuiltIn = false);
internal enum FeedKind { Offline, Folder, NuGet }
internal sealed record SourceInput(string Name, FeedKind Kind = FeedKind.Offline, string? Location = null, int Protocol = 3,
    FeedCredentials? Credentials = null);
internal sealed record PackageSourceEntry(Guid Id, string Name, bool Archived = false, bool BuiltIn = false,
    FeedKind Kind = FeedKind.Offline, string? Location = null, int Protocol = 3, bool Authenticated = false,
    IReadOnlyList<PackageSelection>? DeletedPackages = null);
internal sealed record ArchiveInput(bool Archived);
internal sealed record TrashBatchInput(Guid[] Ids);
internal sealed record TrashBatchResult(IReadOnlyList<Guid> Moved, IReadOnlyList<Guid> NotMoved);
internal enum TrashItemKind { Unspecified, Recipe, BaseImage, PackageSource, Build, PackageVersion, HostDefinition }
internal sealed record TrashItem(TrashItemKind Kind, Guid Id, PackageSelection? Package = null);
internal sealed record RestoreTrashInput(TrashItem[] Items);
internal sealed record RestoreTrashResult(IReadOnlyList<TrashItem> Restored, IReadOnlyList<TrashItem> NotRestored);
internal sealed record PackageArchiveInput(PackageSelection Package, bool Archived);
internal sealed record PackageSelection(string Id, string Version)
{
    internal string FileName => $"{Id}.{Version}.nupkg".ToLowerInvariant();
}

internal sealed partial class Workspace
{
    // Historical recipes store the built-in ID, not its digest. Resolve it once
    // per workspace so a Studio upgrade cannot retarget an existing recipe.
    private string StockPinPath => Path.Combine(applicationRoot, "stock-image.json");
    private bool HasStockRecipes => Editions().SelectMany(Images).Any(image => image.BaseId == Guid.Empty);
    private string StockReference => File.Exists(StockPinPath)
        ? Read<string>(StockPinPath) switch
        {
            BaseImage => BaseImage,
            PreviousBaseImage => PreviousBaseImage,
            _ => throw new InvalidDataException("This workspace uses an unknown stock image.")
        }
        : HasStockRecipes ? PreviousBaseImage : BaseImage;
    // Called under the workspace edit lock, before an old recipe can disappear.
    private void PinStockHost(bool savingStock = false)
    {
        if (File.Exists(StockPinPath)) return;
        if (HasStockRecipes) Write(StockPinPath, PreviousBaseImage);
        else if (savingStock) Write(StockPinPath, BaseImage);
    }

    private BaseImageEntry StockBase => new(Guid.Empty, "Stock CShells Host", StockReference, Platforms, BuiltIn: true);
    private static readonly PackageSourceEntry SampleSource = new(Guid.Empty, "Bundled Hello sample", BuiltIn: true);
    private static readonly PackageSelection SamplePackage = new(PackageId, PackageVersion);
    private static readonly Regex RepositoryDigest = new(
        @"\A[a-z0-9][a-z0-9.-]*(?::[0-9]+)?/[a-z0-9][a-z0-9._/-]*@sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PackageIdentity = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant);

    internal IReadOnlyList<BaseImageEntry> BaseImages() =>
        [GetBase(Guid.Empty), .. ReadDirectory<BaseImageEntry>(Path.Combine(root, "bases")).OrderBy(entry => entry.Name)];

    internal IReadOnlyList<PackageSourceEntry> PackageSources() =>
        ReadDirectory<PackageSourceEntry>(Path.Combine(root, "sources")).OrderBy(entry => entry.Name).ToArray();

    private string StockBaseVisibility => Path.Combine(root, "stock-base-archived.json");
    private string SampleSourceVisibility => Path.Combine(root, "sample-source-archived.json");

    internal BaseImageEntry GetBase(Guid id) => id == Guid.Empty
        ? StockBase with { Archived = File.Exists(StockBaseVisibility) && Read<bool>(StockBaseVisibility) }
        : Read<BaseImageEntry>(BasePath(id));
    internal PackageSourceEntry GetSource(Guid id) => id == Guid.Empty
        ? SampleSource with { Archived = File.Exists(SampleSourceVisibility) && Read<bool>(SampleSourceVisibility) }
        : Read<PackageSourceEntry>(SourcePath(id));

    internal BaseImageEntry RegisterBase(BaseImageInput input)
    {
        var name = Label(input.Name, "base image");
        var reference = input.Reference?.Trim();
        if (reference is null || reference.Length > 512 || !RepositoryDigest.IsMatch(reference))
            throw new ArgumentException("Enter a registry image pinned with @sha256 and its 64-character digest.");
        if (RequiresRegistryPull(reference))
            throw new ArgumentException("Use Explore → Images to verify and register this base image.");
        if (input.Platforms is not { Length: > 0 } || input.Platforms.Any(platform => !Platforms.Contains(platform)))
            throw new ArgumentException("Choose at least one supported Linux platform.");
        return SaveBase(name, reference, input.Platforms);
    }

    private BaseImageEntry SaveBase(string name, string reference, string[] platforms)
    {
        lock (edits)
        {
            if (BaseImages().Any(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A base image with that name already exists.");
            var entry = new BaseImageEntry(Guid.NewGuid(), name, reference, platforms.Distinct().ToArray());
            Write(BasePath(entry.Id), entry);
            return entry;
        }
    }

    internal BaseImageEntry ArchiveBase(Guid id, bool archived)
    {
        lock (edits)
        {
            var entry = GetBase(id) with { Archived = archived };
            if (entry.BuiltIn)
                Write(StockBaseVisibility, archived);
            else
                Write(BasePath(id), entry);
            return entry;
        }
    }

    internal async Task<PackageSourceEntry> CreateSourceAsync(SourceInput input, CancellationToken token)
    {
        var source = new PackageSourceEntry(Guid.NewGuid(), Label(input.Name, "package source"),
            Kind: input.Kind, Location: input.Location?.Trim(), Protocol: input.Protocol, Authenticated: input.Credentials is not null);
        if (source.Kind == FeedKind.NuGet)
        {
            source = source with { Location = ValidateRemote(source.Location, source.Protocol, input.Credentials) };
            CheckHostedFeed(source);
            await remote.CheckAsync(source, input.Credentials, token);
        }
        else if (source.Kind == FeedKind.Folder && input.Credentials is null)
            source = source with { Location = DescribeFolder(ResolveFolder(source.Location)).Location };
        else if (source.Kind != FeedKind.Offline || source.Location is not null || source.Authenticated)
            throw new ArgumentException("Choose a supported package source type.");

        lock (edits)
        {
            if (PackageSources().Any(entry => entry.Name.Equals(source.Name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A package source with that name already exists.");
            if (input.Credentials is { } credentials)
                secrets.Save(source.Id, BindCredentials(source, credentials));
            try
            {
                Write(SourcePath(source.Id), source);
            }
            catch
            {
                if (source.Authenticated)
                    secrets.Remove(source.Id);
                throw;
            }
        }
        return source;
    }

    internal PackageSourceEntry ArchiveSource(Guid id, bool archived)
    {
        lock (edits)
        {
            var source = GetSource(id) with { Archived = archived };
            if (hostedWorkspace && source.Authenticated && !canManageTemplates)
                throw new FeedConnectionException("Only a workspace owner can manage a private feed.");
            if (source.BuiltIn)
                Write(SampleSourceVisibility, archived);
            else
                Write(SourcePath(id), source);
            return source;
        }
    }

    internal IReadOnlyList<PackageSelection> Packages(Guid id)
    {
        var source = GetSource(id);
        if (source.BuiltIn)
            return [SamplePackage];
        try
        {
            return LocalArchives(source).Select(item => item.Package).Where(package => !PackageInTrash(source, package)).Distinct()
                .OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Version).ToArray();
        }
        catch (Exception error) when (source.Kind == FeedKind.Folder && error is IOException or UnauthorizedAccessException)
        {
            throw new FeedConnectionException("Cannot read all packages. Check the worker’s feed mount and permissions.");
        }
    }

    private static bool PackageInTrash(PackageSourceEntry source, PackageSelection package) =>
        source.DeletedPackages?.Any(deleted => SamePackage(deleted, package)) == true;

    internal PackageSourceEntry ArchivePackage(Guid id, PackageArchiveInput input)
    {
        if (!IsExactPackage(input.Package))
            throw new ArgumentException("Choose an exact package ID and version.");
        lock (edits)
        {
            var source = GetSource(id);
            if (source.BuiltIn || source.Kind != FeedKind.Offline)
                throw new ArgumentException("Only versions uploaded to Studio can be deleted individually.");
            var path = Path.Combine(FeedDirectory(id), input.Package.FileName);
            if (!File.Exists(path))
                throw new FileNotFoundException();
            var package = ReadPackage(path);
            var deleted = (source.DeletedPackages ?? []).Where(item => !SamePackage(item, package)).ToList();
            if (input.Archived)
                deleted.Add(package);
            source = source with { DeletedPackages = deleted.Count == 0 ? null : deleted.ToArray() };
            Write(SourcePath(id), source);
            return source;
        }
    }

    internal async Task<PackageSelection> AddPackageAsync(Guid id, Stream upload, CancellationToken token)
    {
        var source = GetSource(id);
        if (source.BuiltIn || source.Archived || source.Kind != FeedKind.Offline)
            throw new ArgumentException("Choose an active upload source to add archives.");
        var directory = Directory.CreateDirectory(FeedDirectory(id)).FullName;
        var temporary = Path.Combine(directory, $"{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = File.Create(temporary))
                await upload.CopyToAsync(stream, token);
            PackageSelection package;
            try
            {
                package = ReadPackage(temporary);
            }
            catch (Exception error) when (error is InvalidDataException or XmlException)
            {
                throw new ArgumentException("Choose a valid .nupkg with an exact package ID and version.", error);
            }
            lock (edits)
            {
                source = GetSource(id);
                if (source.Archived)
                    throw new ArgumentException("Restore this package source before adding archives.");
                if (PackageInTrash(source, package))
                    throw new ArgumentException("This version is in Trash. Restore it to make it available again.");
                var destination = Path.Combine(directory, package.FileName);
                if (!File.Exists(destination))
                    File.Move(temporary, destination);
                else if (HashPackage(temporary) != HashPackage(destination))
                    throw new ArgumentException("That package ID and version already exist with different bytes. Use a new version.");
            }
            return package;
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private static PackageSelection ReadPackage(string path)
    {
        using var archive = ZipFile.OpenRead(path);
        var manifests = archive.Entries.Where(entry => entry.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)
            && !entry.FullName.Contains('/') && !entry.FullName.Contains('\\')).Take(2).ToArray();
        if (manifests is not [{ Length: <= 524288 } manifest])
            throw new InvalidDataException("A package needs a single NuGet manifest.");
        using var reader = XmlReader.Create(manifest.Open(), new XmlReaderSettings
        {
            CloseInput = true, DtdProcessing = DtdProcessing.Prohibit, MaxCharactersInDocument = 524288
        });
        var document = XDocument.Load(reader).Root;
        var metadata = document?.Element(document.Name.Namespace + "metadata");
        var id = metadata?.Element(metadata.Name.Namespace + "id")?.Value.Trim() ?? "";
        var version = metadata?.Element(metadata.Name.Namespace + "version")?.Value.Trim();
        if (!PackageIdentity.IsMatch(id) || version is not { Length: <= 100 }
            || !NuGetVersion.TryParse(version, out var exact))
            throw new InvalidDataException("The NuGet manifest has an invalid package ID or version.");
        // NuGet strips build metadata from archive identities (e.g. 10.0.9+MySQL26.7.0).
        // Requested versions still have to be normalized and locks verify the exact bytes.
        return new PackageSelection(id, exact.ToNormalizedString());
    }

    private static bool IsExactPackage(PackageSelection? package) =>
        package is not null && package.Id is { } id && PackageIdentity.IsMatch(id)
        && package.Version is { Length: <= 100 } version && NuGetVersion.TryParse(version, out var exact)
        && !exact.HasMetadata && exact.ToNormalizedString() == version;

    private static string Label(string? value, string subject)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 60 || name.Any(char.IsControl))
            throw new ArgumentException($"Enter a {subject} name up to 60 characters.");
        return name;
    }

    private string ReviewHash(string path) => reviewPackages?.PackageHash(path) ?? HashPackage(path, timings);

    internal static string HashPackage(string path, Cloud.ReviewTimings? review = null)
    {
        using var measure = review?.PinHash.Start();
        using var stream = File.OpenRead(path);
        return "sha512:" + Convert.ToBase64String(SHA512.HashData(stream));
    }

    private string BasePath(Guid id) => Path.Combine(root, "bases", $"{id:N}.json");
    private string SourcePath(Guid id) => Path.Combine(root, "sources", $"{id:N}.json");
    private string FeedDirectory(Guid id) => Path.Combine(root, "sources", $"{id:N}");
}
