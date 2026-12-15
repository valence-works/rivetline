using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using NuGet.Versioning;

namespace ValenceWorks.Rivetline.Studio;

internal sealed record BaseImageInput(string Name, string Reference, string[] Platforms);
internal sealed record BaseImageEntry(Guid Id, string Name, string Reference, string[] Platforms, bool Archived = false, bool BuiltIn = false);
internal sealed record OfflineSource(Guid Id, string Name, bool Archived = false, bool BuiltIn = false);
internal sealed record ArchiveInput(bool Archived);
internal sealed record PackageSelection(string Id, string Version)
{
    internal string FileName => $"{Id}.{Version}.nupkg".ToLowerInvariant();
}

internal sealed partial class Workspace
{
    private static readonly BaseImageEntry StockBase = new(Guid.Empty, "Stock CShells Host", BaseImage, Platforms, BuiltIn: true);
    private static readonly OfflineSource SampleSource = new(Guid.Empty, "Bundled Hello sample", BuiltIn: true);
    private static readonly PackageSelection SamplePackage = new(PackageId, PackageVersion);
    private static readonly Regex RepositoryDigest = new(
        @"\A[a-z0-9][a-z0-9.-]*(?::[0-9]+)?/[a-z0-9][a-z0-9._/-]*@sha256:[0-9a-f]{64}\z", RegexOptions.CultureInvariant);
    private static readonly Regex PackageIdentity = new(@"\A[A-Za-z0-9][A-Za-z0-9._-]{0,99}\z", RegexOptions.CultureInvariant);

    internal IReadOnlyList<BaseImageEntry> BaseImages() =>
        [StockBase, .. ReadDirectory<BaseImageEntry>(Path.Combine(root, "bases")).OrderBy(entry => entry.Name)];

    internal IReadOnlyList<OfflineSource> PackageSources() =>
        [SampleSource, .. ReadDirectory<OfflineSource>(Path.Combine(root, "sources")).OrderBy(entry => entry.Name)];

    internal BaseImageEntry GetBase(Guid id) => id == Guid.Empty ? StockBase : Read<BaseImageEntry>(BasePath(id));
    internal OfflineSource GetSource(Guid id) => id == Guid.Empty ? SampleSource : Read<OfflineSource>(SourcePath(id));

    internal BaseImageEntry RegisterBase(BaseImageInput input)
    {
        var name = Label(input.Name, "base image");
        var reference = input.Reference?.Trim();
        if (reference is null || reference.Length > 512 || !RepositoryDigest.IsMatch(reference))
            throw new ArgumentException("Enter a registry image pinned with @sha256 and its 64-character digest.");
        if (input.Platforms is not { Length: > 0 } || input.Platforms.Any(platform => !Platforms.Contains(platform)))
            throw new ArgumentException("Choose at least one supported Linux platform.");
        lock (edits)
        {
            if (BaseImages().Any(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A base image with that name already exists.");
            var entry = new BaseImageEntry(Guid.NewGuid(), name, reference, input.Platforms.Distinct().ToArray());
            Write(BasePath(entry.Id), entry);
            return entry;
        }
    }

    internal BaseImageEntry ArchiveBase(Guid id, bool archived)
    {
        lock (edits)
        {
            var entry = GetBase(id);
            if (entry.BuiltIn)
                throw new ArgumentException("The built-in stock host stays available for the Hello example.");
            entry = entry with { Archived = archived };
            Write(BasePath(id), entry);
            return entry;
        }
    }

    internal OfflineSource CreateSource(string input)
    {
        var name = Label(input, "package source");
        lock (edits)
        {
            if (PackageSources().Any(entry => entry.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                throw new ArgumentException("A package source with that name already exists.");
            var source = new OfflineSource(Guid.NewGuid(), name);
            Write(SourcePath(source.Id), source);
            return source;
        }
    }

    internal OfflineSource ArchiveSource(Guid id, bool archived)
    {
        lock (edits)
        {
            var source = GetSource(id);
            if (source.BuiltIn)
                throw new ArgumentException("The bundled sample source stays available for the Hello example.");
            source = source with { Archived = archived };
            Write(SourcePath(id), source);
            return source;
        }
    }

    internal IReadOnlyList<PackageSelection> Packages(Guid id)
    {
        var source = GetSource(id);
        if (source.BuiltIn)
            return [SamplePackage];
        var directory = FeedDirectory(id);
        return Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory, "*.nupkg").Select(ReadPackage)
                .OrderBy(item => item.Id, StringComparer.OrdinalIgnoreCase).ThenBy(item => item.Version).ToArray()
            : [];
    }

    internal async Task<PackageSelection> AddPackageAsync(Guid id, Stream upload, CancellationToken token)
    {
        var source = GetSource(id);
        if (source.BuiltIn || source.Archived)
            throw new ArgumentException("Choose an active offline package source to add archives.");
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
                if (GetSource(id).Archived)
                    throw new ArgumentException("Restore this package source before adding archives.");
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
            || !NuGetVersion.TryParse(version, out var exact) || exact.HasMetadata)
            throw new InvalidDataException("The NuGet manifest has an invalid package ID or version.");
        return new PackageSelection(id, exact.ToNormalizedString());
    }

    private static string Label(string? value, string subject)
    {
        var name = value?.Trim();
        if (string.IsNullOrEmpty(name) || name.Length > 60 || name.Any(char.IsControl))
            throw new ArgumentException($"Enter a {subject} name up to 60 characters.");
        return name;
    }

    private static string HashPackage(string path)
    {
        using var stream = File.OpenRead(path);
        return "sha512:" + Convert.ToBase64String(SHA512.HashData(stream));
    }

    private string ArchivePath(Guid source, PackageSelection package) =>
        Path.Combine(source == Guid.Empty ? sample : FeedDirectory(source), package.FileName);

    private string BasePath(Guid id) => Path.Combine(root, "bases", $"{id:N}.json");
    private string SourcePath(Guid id) => Path.Combine(root, "sources", $"{id:N}.json");
    private string FeedDirectory(Guid id) => Path.Combine(root, "sources", $"{id:N}");
}
