using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// Owned by one ETag-checked snapshot under the workspace lock. Store only the
// unmodified CLI output. Studio mutates the parsed tree and must get a fresh one.
internal sealed class ReviewPlans
{
    private const int MaxEntries = 8, MaxBytes = 4 * 1024 * 1024;
    private readonly Dictionary<string, byte[]> results = new(StringComparer.Ordinal);
    private readonly Queue<string> insertionOrder = new();
    private int size;

    // Only the operator's standalone pilot CLI has this five-document contract.
    private static readonly string[] CliFiles =
        ["ValenceWorks.Keelchart.dll", "keelchart.deps.json", "keelchart.dll", "keelchart.runtimeconfig.json"];

    internal static bool Supports(string planner) =>
        Directory.EnumerateFileSystemEntries(Path.Combine(planner, "cli")).Select(Path.GetFileName)
            .Order(StringComparer.Ordinal).SequenceEqual(CliFiles);

    internal static string? Key(string planner, string directory, string intent, CancellationToken token)
    {
        if (!Supports(planner)) return null;

        using var key = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string path)
        {
            token.ThrowIfCancellationRequested();
            using var stream = File.OpenRead(path);
            key.AppendData(SHA256.HashData(stream));
        }
        Add(Path.Combine(planner, "revision"));
        foreach (var file in CliFiles) Add(Path.Combine(planner, "cli", file));
        foreach (var file in new[] { intent, "catalog.json", "preset.json", "mappings.json", "inventory.json" })
            Add(Path.Combine(directory, file));
        return Convert.ToHexStringLower(key.GetHashAndReset());
    }

    internal JsonNode? Read(string key) => results.TryGetValue(key, out var output) ? JsonNode.Parse(output) : null;

    internal void Remember(string key, string output)
    {
        var length = Encoding.UTF8.GetByteCount(output);
        if (length > MaxBytes || results.ContainsKey(key)) return;
        while (results.Count >= MaxEntries || size + length > MaxBytes)
        {
            results.Remove(insertionOrder.Dequeue(), out var oldest);
            size -= oldest!.Length;
        }
        results.Add(key, Encoding.UTF8.GetBytes(output));
        insertionOrder.Enqueue(key);
        size += length;
    }
}
