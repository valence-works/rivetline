using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ValenceWorks.Rivetline;

// Generate a private BuildKit context. Only the files explicitly mapped by the recipe enter the image.
internal static partial class AssemblyContext
{
    internal sealed record DeclaredContext(string Directory, IReadOnlyList<(string Source, string Destination)> Files);

    internal static async Task<DeclaredContext> PrepareAsync(TargetRecipe target, string root, string workspace,
        IReadOnlyList<PackageArchive> packages, CancellationToken token)
    {
        var plan = target.Assembly!;
        var source = Path.GetFullPath(target.Context, root);
        if (File.GetAttributes(source).HasFlag(FileAttributes.ReparsePoint) || !Directory.Exists(source))
            throw Invalid("Choose an existing context directory without symbolic links.");
        var context = Directory.CreateDirectory(Path.Combine(workspace, "declared")).FullName;
        // Sources are relative to the verified workspace snapshot, destinations are Linux image paths.
        var files = new List<(string Source, string Destination)>();
        var instructions = new StringBuilder("FROM rivetline-base\n");
        var destinations = new HashSet<string>(StringComparer.Ordinal);
        if (plan.NuplaneFeed is { } feed)
        {
            if (plan.NuplaneTo is null || !Component().IsMatch(feed))
                throw Invalid("Use nuplaneFeed with nuplaneTo and a simple feed name.");
            // The lock covers these instructions, not the generated Nuplane files that carry the name.
            Line($"# Nuplane feed: {feed}");
        }
        if (packages.Count != 0)
        {
            if (plan.PackagesTo == null) throw Invalid("Choose a destination for the selected packages.");
            var folder = Absolute(plan.PackagesTo);
            var preserve = (plan.PreservePackageCase ?? []).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var individual = preserve.Count > 0;
            if (!individual)
                Line($"COPY --from=rivetline-packages /*.nupkg {folder}/");
            foreach (var package in packages)
            {
                var name = $"{package.Id}.{package.Version}.nupkg";
                var normalized = Relative(name.ToLowerInvariant());
                var installed = preserve.Remove(package.Id) ? Relative(name) : normalized;
                var destination = $"{folder}/{installed}";
                files.Add((Path.Combine("packages", normalized), destination));
                if (individual)
                    Line($"COPY --from=rivetline-packages /{normalized} {destination}");
            }
            if (preserve.Count > 0) throw Invalid("Unknown package in preservePackageCase.");
            if (plan.NuplaneTo is { } profile)
            {
                Line($"COPY --from=rivetline-packages /nuplane.lock.json /profile-desired.json {Absolute(profile)}/");
                foreach (var name in new[] { "nuplane.lock.json", "profile-desired.json" })
                    files.Add((Path.Combine("packages", name), $"{profile}/{name}"));
            }
        }
        else if (plan.PackagesTo != null || plan.NuplaneTo != null || plan.PreservePackageCase != null)
            throw Invalid("A package destination requires a non-empty package set.");

        foreach (var (file, to) in plan.Files ?? [])
        {
            var path = source;
            foreach (var component in Relative(file).Split('/'))
            {
                path = Path.Combine(path, component);
                if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint))
                    throw Invalid("Assembly files cannot traverse symbolic links.");
            }
            await DistributionFiles.CopyAsync(path, AddFile(to), token);
        }
        foreach (var file in plan.Extract ?? [])
        {
            if (file is null) throw Invalid("Invalid package extraction.");
            var package = packages.SingleOrDefault(p => p.Id.Equals(file.Package, StringComparison.OrdinalIgnoreCase))
                ?? throw Invalid("Select the package before extracting a file.");
            var name = $"{package.Id}.{package.Version}.nupkg".ToLowerInvariant();
            using var zip = ZipFile.OpenRead(Path.Combine(workspace, "packages", name));
            var member = Relative(file.Path);
            var entry = zip.Entries.SingleOrDefault(e => e.FullName == member)
                ?? throw Invalid("The package does not contain the requested file.");
            await using var input = await entry.OpenAsync(token);
            await using var output = File.Create(AddFile(file.To));
            await input.CopyToAsync(output, token);
        }
        foreach (var (path, targetPath) in plan.Links ?? [])
        {
            var link = Destination(path);
            // Never replace a non-empty directory, a file or an existing symlink.
            Line($"RUN if [ -d {link} ]; then rmdir {link}; fi && ln -s {Absolute(targetPath)} {link}");
        }
        foreach (var (key, value) in plan.Environment ?? [])
        {
            if (!Variable().IsMatch(key) || value is null || value.Any(char.IsControl) || value.Contains('$'))
                throw Invalid("Use literal single-line environment values and valid variable names.");
            Line($"ENV {key}=\"{value.Replace("\\", "\\\\").Replace("\"", "\\\"")}\"");
        }
        if (plan.Entrypoint is { } entrypoint)
        {
            if (entrypoint.Length == 0 || entrypoint.Any(v => v is null || v.Contains('\0')))
                throw Invalid("Expected an executable and its arguments.");
            Line("ENTRYPOINT " + JsonSerializer.Serialize(entrypoint));
        }
        await File.WriteAllTextAsync(Path.Combine(context, "Dockerfile"), instructions.ToString(), token);
        return new DeclaredContext(context, files);

        void Line(string line) => instructions.Append(line).Append('\n');

        string Destination(string path) => destinations.Add(Absolute(path)) ? path :
            throw Invalid("Duplicate file or link destination.");

        string AddFile(string path)
        {
            var destination = Destination(path);
            var name = $"file-{destinations.Count}";
            files.Add((Path.Combine("context", name), destination));
            Line($"COPY {name} {destination}");
            return Path.Combine(context, name);
        }
    }

    private static BuildInputException Invalid(string message) => new(DistributionFailureCategory.InvalidInput, message);

    internal static string Absolute(string path) => path?.StartsWith('/') == true ? "/" + Relative(path[1..]) :
        throw Invalid("Expected an absolute Linux image path.");

    private static string Relative(string path) =>
        !string.IsNullOrEmpty(path) && path.Split('/').All(part => Component().IsMatch(part) && part is not "." and not "..")
            ? path : throw Invalid("Use simple file paths without traversal or wildcards.");

    [GeneratedRegex(@"\A[A-Za-z0-9._+-]+\z")]
    private static partial Regex Component();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_-]*\z")]
    private static partial Regex Variable();
}
