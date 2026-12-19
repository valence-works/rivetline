namespace ValenceWorks.Rivetline.Studio;

internal sealed record MountedFolder(string Location, string WorkerPath, string? HostPath);
internal sealed record FolderPage(MountedFolder Folder, string[] Children, int? NextOffset);

internal sealed partial class Workspace
{
    // The host path is display-only. All filesystem operations start at the worker's mount.
    private readonly string? feedMountLabel = config["RIVETLINE_FEED_MOUNT_LABEL"];
    private readonly string mountedFeeds = Path.TrimEndingDirectorySeparator(
        Path.GetFullPath(config["RIVETLINE_LOCAL_FEED_ROOT"] ?? "/feeds"));

    private MountedFolder DescribeFolder(string path)
    {
        var relative = Path.GetRelativePath(mountedFeeds, path).Replace(Path.DirectorySeparatorChar, '/');
        var host = string.IsNullOrWhiteSpace(feedMountLabel) ? null : feedMountLabel;
        if (host is not null && relative != ".")
            host = host.TrimEnd('/', '\\') + "/" + relative;
        return new MountedFolder(relative, path, host);
    }

    internal FolderPage BrowseFolders(string location, int offset, CancellationToken token)
    {
        const int pageSize = 50;
        if (offset is < 0 or > int.MaxValue - pageSize)
            throw new FeedConnectionException("Choose a valid folder page.");
        var path = ResolveFolder(location);
        var folder = DescribeFolder(path);
        var prefix = folder.Location == "." ? "" : folder.Location + "/";
        try
        {
            var options = new EnumerationOptions { AttributesToSkip = FileAttributes.ReparsePoint, IgnoreInaccessible = false };
            var names = new DirectoryInfo(path).EnumerateDirectories("*", options)
                .Select(child =>
                {
                    token.ThrowIfCancellationRequested();
                    return child.Name;
                })
                .Where(name => IsValidLocation(prefix + name))
                .Order(StringComparer.OrdinalIgnoreCase).ThenBy(name => name, StringComparer.Ordinal)
                .Skip(offset).Take(pageSize + 1).ToArray();
            return new FolderPage(folder, names.Take(pageSize).ToArray(), names.Length > pageSize ? offset + pageSize : null);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new FeedConnectionException("Cannot read this folder. Check the worker’s feed mount and permissions.");
        }
    }

    private string ResolveFolder(string? location)
    {
        if (hostedWorkspace)
            throw new FeedConnectionException("Mounted folders require self-hosted Studio. Upload the packages or connect a NuGet feed.");
        var path = ValidateFolderLocation(location);
        var directory = new DirectoryInfo(mountedFeeds);
        // Check each component before opening its children, including previously saved sources.
        CheckDirectory(directory);
        foreach (var part in Path.GetRelativePath(mountedFeeds, path).Split(Path.DirectorySeparatorChar))
        {
            if (part == ".") continue;
            directory = new DirectoryInfo(Path.Combine(directory.FullName, part));
            CheckDirectory(directory);
        }
        return path;

        static void CheckDirectory(DirectoryInfo directory)
        {
            if (!directory.Exists)
                throw new FeedConnectionException("Folder unavailable. Check the worker’s feed mount and permissions.");
            if (directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new FeedConnectionException("Choose a mounted folder without symbolic links in its path.");
        }
    }

    // Backup import validates a portable relative location without accessing the server's filesystem.
    private string ValidateFolderLocation(string? location)
    {
        if (location is null || !IsValidLocation(location))
            throw new FeedConnectionException("Choose a folder inside the mounted feeds directory.");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(location, mountedFeeds));
    }

    private static bool IsValidLocation(string location) =>
        location.Length is > 0 and <= 512 && location == location.Trim() && !Path.IsPathRooted(location)
        && !location.Contains('\\') && !location.Contains(':') && !location.Any(char.IsControl)
        && !location.Split('/').Contains("..");
}
