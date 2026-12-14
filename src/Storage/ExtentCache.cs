using System.Security.Cryptography;

namespace System.Data.SqlServerCe;

// The source file can be replaced while older readers are still active.
// Keep immutable encoded extents in a private, session-scoped backing file.
// A record belongs to one generation of a block. Forks can share records.
internal sealed class ExtentCache(int capacity, string? directory) : IDisposable
{
    internal sealed class Record(long offset, byte[] hash)
    {
        internal readonly long Offset = offset;
        internal readonly byte[] Hash = hash;
    }

    FileStream? storage;
    readonly Queue<(long Offset, WeakReference<Record> Owner)> slots = new();
    readonly Dictionary<Record, LinkedListNode<(Record Key, byte[] Data)>> resident = new();
    readonly LinkedList<(Record Key, byte[] Data)> recent = new();
    internal int Capacity => capacity;
    internal bool Active => storage != null;

    static FileStream Create(string? directory)
    {
        string path = Path.Combine(string.IsNullOrEmpty(directory) ? Path.GetTempPath() : directory,
            $"sqlce-{Guid.NewGuid():N}.tmp");
        var options = new FileStreamOptions
        {
            Mode = FileMode.CreateNew,
            Access = FileAccess.ReadWrite,
            Share = FileShare.None,
            Options = FileOptions.RandomAccess,
            BufferSize = 1
        };
        if (OperatingSystem.IsWindows()) options.Options |= FileOptions.DeleteOnClose;
        else options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        var file = new FileStream(path, options);
        // Unlink before writing any data. An open Unix handle remains usable.
        if (!OperatingSystem.IsWindows())
        {
            try { File.Delete(path); }
            catch { file.Dispose(); throw; }
        }
        return file;
    }

    internal Record Add(byte[] encoded, bool retain = false)
    {
        lock (recent)
        {
            var file = storage ??= Create(directory);
            // A live snapshot (including any reader) holds a strong reference
            // to its records. Bound the work to find a reusable slot per write.
            long offset = file.Length;
            int attempts = Math.Min(8, slots.Count);
            while (attempts-- > 0)
            {
                var slot = slots.Dequeue();
                if (!slot.Owner.TryGetTarget(out _))
                {
                    offset = slot.Offset;
                    break;
                }
                slots.Enqueue(slot);
            }
            var record = new Record(offset, SHA256.HashData(encoded));
            file.Position = offset;
            file.Write(encoded);
            slots.Enqueue((offset, new(record)));
            if (retain) Remember(record, encoded);
            return record;
        }
    }

    internal byte[] Get(Record record)
    {
        lock (recent)
        {
            var file = storage!;
            if (resident.TryGetValue(record, out var node))
            {
                if (recent.First != node)
                {
                    recent.Remove(node);
                    recent.AddFirst(node);
                }
                return node.Value.Data;
            }
            // Never recycle an evicted array. A concurrent reader may still
            // hold a span over it after it leaves the cache.
            var bytes = GC.AllocateUninitializedArray<byte>(PageImage.Extent);
            file.Position = record.Offset;
            file.ReadExactly(bytes);
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(bytes, digest);
            if (!digest.SequenceEqual(record.Hash))
                throw new InvalidDataException("Temporary SDF extent changed.");
            Remember(record, bytes);
            return bytes;
        }
    }

    void Remember(Record record, byte[] bytes)
    {
        if (resident.Count == capacity)
        {
            resident.Remove(recent.Last!.Value.Key);
            recent.RemoveLast();
        }
        resident.Add(record, recent.AddFirst((record, bytes)));
    }

    public void Dispose() => storage?.Dispose();
}
