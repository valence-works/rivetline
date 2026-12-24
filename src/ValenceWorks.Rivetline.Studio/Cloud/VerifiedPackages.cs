using System.Buffers;
using System.Collections.Concurrent;
using System.Security.Cryptography;

namespace ValenceWorks.Rivetline.Studio.Cloud;

// One budget for the replica's catalog snapshots, including active leases.
// Above the limit we still verify the file, without keeping a copy.
internal sealed class VerificationBudget(long capacity = 224L * 1024 * 1024)
{
    private long remaining = capacity;

    internal bool Reserve(int size)
    {
        if (Interlocked.Add(ref remaining, -size) >= 0) return true;
        Release(size);
        return false;
    }

    internal void Release(long size) => Interlocked.Add(ref remaining, size);
}

// Lives exactly as long as one workspace snapshot. Neither the file path,
// timestamps nor the blob ETag establish that local bytes are unchanged.
internal sealed class VerifiedPackages(VerificationBudget budget)
{
    private sealed record Content(byte[] Bytes, string Pin);
    private readonly ConcurrentDictionary<string, Content> files = new(StringComparer.Ordinal);
    private long reserved;

    internal bool Capture(string file, string expected, CancellationToken token)
    {
        using var stream = File.OpenRead(file);
        if (stream.Length is not (> 0 and <= 48 * 1024 * 1024)) return false;
        int length = checked((int)stream.Length);
        if (!budget.Reserve(length)) return false;
        Interlocked.Add(ref reserved, length);
        token.ThrowIfCancellationRequested();
        var bytes = GC.AllocateUninitializedArray<byte>(length);
        stream.ReadExactly(bytes);
        var hash = SHA512.HashData(bytes);
        if (stream.ReadByte() != -1 || Convert.ToHexStringLower(hash) != expected)
            throw new InvalidDataException("Catalog package content changed.");
        files[file] = new(bytes, "sha512:" + Convert.ToBase64String(hash));
        return true;
    }

    // Only share the private reference. Each copy must match it independently.
    internal void Copied(string source, string destination)
    {
        if (files.TryGetValue(source, out var content)) files[destination] = content;
    }

    internal string? Match(string file, ReviewTimings? timings)
    {
        if (!files.TryGetValue(file, out var content)) return null;
        using var measure = timings?.Compare.Start();
        using var stream = File.OpenRead(file);
        if (stream.Length != content.Bytes.Length) return null;
        var buffer = ArrayPool<byte>.Shared.Rent(64 * 1024);
        try
        {
            ReadOnlySpan<byte> remaining = content.Bytes;
            while (!remaining.IsEmpty)
            {
                int count = stream.Read(buffer.AsSpan(0, Math.Min(buffer.Length, remaining.Length)));
                if (count == 0 || !remaining[..count].SequenceEqual(buffer.AsSpan(0, count))) return null;
                remaining = remaining[count..];
            }
            return stream.ReadByte() == -1 ? content.Pin : null;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    internal void Clear()
    {
        files.Clear();
        budget.Release(Interlocked.Exchange(ref reserved, 0));
    }
}
