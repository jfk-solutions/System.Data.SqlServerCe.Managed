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
            ReadRecord(file, record, bytes);
            if (!Valid(record, bytes)) throw new InvalidDataException("Temporary SDF extent changed.");
            Remember(record, bytes);
            return bytes;
        }
    }

    static void ReadRecord(FileStream file, Record record, byte[] bytes)
    {
        file.Position = record.Offset;
        file.ReadExactly(bytes);
    }

    static bool Valid(Record record, byte[] bytes)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bytes, digest);
        return digest.SequenceEqual(record.Hash);
    }

    // Publication walks the image several times. Bypass LRU admission so
    // sequential I/O cannot evict the query working set. Scratch buffers
    // never enter the cache and are reused only after the consumer advances.
    internal sealed class Scan(ExtentCache cache)
    {
        internal const int Width = 16;
        readonly byte[][] scratch = new byte[Width][];
        readonly byte[][] data = new byte[Width][];
        readonly Record?[] pending = new Record[Width];
        static readonly ParallelOptions Options = new() { MaxDegreeOfParallelism = 4, TaskScheduler = TaskScheduler.Default };

        internal ReadOnlyMemory<byte> this[int i] => data[i];

        internal void Load(object?[] blocks, int first, int count)
        {
            int misses = 0;
            lock (cache.recent)
            {
                for (int i = 0; i < count; i++)
                {
                    var record = (Record)blocks[first + i]!;
                    if (cache.resident.TryGetValue(record, out var node))
                    {
                        data[i] = node.Value.Data;
                        pending[i] = null;
                        continue;
                    }
                    data[i] = scratch[i] ??= GC.AllocateUninitializedArray<byte>(PageImage.Extent);
                    ReadRecord(cache.storage!, record, data[i]);
                    pending[i] = record;
                    misses++;
                }
            }

            // Hash only private bytes outside the file lock. No worker
            // accesses the connection or a shared stream.
            int invalid = 0;
            void Verify(int i)
            {
                if (pending[i] is { } record && !Valid(record, data[i]))
                    Interlocked.Exchange(ref invalid, 1);
            }
            if (misses >= 4 && Environment.ProcessorCount > 1)
                Parallel.For(0, count, Options, Verify);
            else
                for (int i = 0; i < count; i++) Verify(i);
            if (invalid != 0) throw new InvalidDataException("Temporary SDF extent changed.");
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
