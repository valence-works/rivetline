using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ValenceWorks.Rivetline;

internal static class DistributionFiles
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    internal static async Task<T> ReadAsync<T>(string path, CancellationToken token, bool lenient = false)
    {
        await using var stream = File.OpenRead(path);
        var options = lenient ? new JsonSerializerOptions(Json)
            { UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip } : Json;
        return await JsonSerializer.DeserializeAsync<T>(stream, options, token)
            ?? throw new InvalidOperationException($"Expected JSON data in '{Path.GetFileName(path)}'.");
    }

    internal static async Task WriteAsync<T>(string path, T value, CancellationToken token)
    {
        await using var stream = File.Create(path);
        await JsonSerializer.SerializeAsync(stream, value, Json, token);
    }

    internal static async Task<string> WriteNewAsync<T>(string path, T value, CancellationToken token)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await WriteAsync(temporary, value, token);
            var hash = await HashAsync(temporary, token);
            token.ThrowIfCancellationRequested();
            File.Move(temporary, path);
            return hash;
        }
        catch
        {
            TryCleanup(() => File.Delete(temporary));
            throw;
        }
    }

    internal static void TryCleanup(Action action)
    {
        try { action(); }
        catch
        {
            // Cleanup is secondary to both the original failure and the already committed receipt.
        }
    }

    internal static async Task<string> HashAsync(string path, CancellationToken token)
    {
        await using var stream = File.OpenRead(path);
        return "sha256:" + Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, token));
    }

    internal static (T Model, string Hash) ReadSnapshot<T>(byte[] bytes) =>
        (JsonSerializer.Deserialize<T>(bytes, Json) ?? throw new InvalidOperationException("Expected a JSON document."),
            "sha256:" + Convert.ToHexStringLower(SHA256.HashData(bytes)));

    internal static async Task CopyAsync(string source, string destination, CancellationToken token)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Input '{Path.GetFileName(source)}' must be a regular file.");
        await using var from = File.OpenRead(source);
        await using var to = File.Create(destination);
        await from.CopyToAsync(to, token);
    }

    internal static async Task<string> SnapshotAsync(string source, string destination, CancellationToken token)
    {
        using var tree = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        await SnapshotDirectoryAsync(source, destination, ".", tree, token);
        return "sha256:" + Convert.ToHexStringLower(tree.GetHashAndReset());
    }

    private static async Task SnapshotDirectoryAsync(string source, string destination, string path,
        IncrementalHash tree, CancellationToken token)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException($"Context entry '{path}' must not be a symbolic link.");
        Directory.CreateDirectory(destination);
        Append(tree, "directory");
        Append(tree, path);
        Append(tree, SetMode(source, destination, directory: true));
        foreach (var item in new DirectoryInfo(source).EnumerateFileSystemInfos().OrderBy(item => item.Name, StringComparer.Ordinal))
        {
            var next = path + "/" + item.Name;
            var target = Path.Combine(destination, item.Name);
            if (item is DirectoryInfo)
            {
                await SnapshotDirectoryAsync(item.FullName, target, next, tree, token);
                continue;
            }

            await CopyAsync(item.FullName, target, token);
            Append(tree, "file");
            Append(tree, next);
            Append(tree, SetMode(item.FullName, target, directory: false));
            Append(tree, await HashAsync(target, token));
        }
    }

    private static string SetMode(string source, string destination, bool directory)
    {
        if (OperatingSystem.IsWindows())
            return directory ? "493" : "420";
        const UnixFileMode bits = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        var mode = File.GetUnixFileMode(source) & bits;
        File.SetUnixFileMode(destination, mode);
        return ((int)mode).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void Append(IncrementalHash tree, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        Span<byte> size = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(size, bytes.Length);
        tree.AppendData(size);
        tree.AppendData(bytes);
    }
}
