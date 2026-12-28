using System.Buffers;
using System.Security.Cryptography;
using System.IO.MemoryMappedFiles;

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

    // With no explicit temp directory, keep a bounded prefix in private
    // anonymous paging space. No other handle or file name exposes these
    // bytes. Larger generations still spill to the checked file below.
    const int Chunk = 4 * 1024 * 1024;
    const int MaxChunks = 16;
    static readonly long ProcessLimit = Math.Min(2 * MaxChunks,
        GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / (16L * Chunk));
    static int allocated;
    readonly List<MemoryMappedViewStream> chunks = [];
    bool fileOnly;
    long length;
    FileStream? storage;

    bool TryGrow()
    {
        if (fileOnly || capacity < Chunk / PageImage.Extent || !string.IsNullOrEmpty(directory) || chunks.Count >= MaxChunks) return false;
        if (Interlocked.Increment(ref allocated) > ProcessLimit)
        {
            Interlocked.Decrement(ref allocated);
            return false;
        }
        try
        {
            using var mapping = MemoryMappedFile.CreateNew(null, Chunk);
            chunks.Add(mapping.CreateViewStream());
            return true;
        }
        catch (Exception e) when (e is IOException or OutOfMemoryException or NotSupportedException or UnauthorizedAccessException)
        {
            Interlocked.Decrement(ref allocated);
            return false;
        }
    }

    // Publication consumes each slice synchronously before advancing.
    // Hold a SafeHandle reference across the entire span lifetime, including
    // exceptions and early termination of the comparison iterator.
    sealed unsafe class Mapping : MemoryManager<byte>
    {
        readonly Microsoft.Win32.SafeHandles.SafeMemoryMappedViewHandle handle;
        byte* address;

        internal Mapping(MemoryMappedViewStream view)
        {
            handle = view.SafeMemoryMappedViewHandle;
            byte* start = null;
            handle.AcquirePointer(ref start);
            address = start + view.PointerOffset;
        }

        public override Span<byte> GetSpan() => address == null
            ? throw new ObjectDisposedException(nameof(Mapping)) : new Span<byte>(address, Chunk);
        public override MemoryHandle Pin(int elementIndex = 0) => throw new NotSupportedException();
        public override void Unpin() { }
        protected override void Dispose(bool disposing)
        {
            if (address == null) return;
            address = null;
            handle.ReleasePointer();
        }
    }

    // Reserve consecutive slots before starting independent reads. Mapping
    // allocations can fail partway through. The ordinary loader handles
    // the remaining extents, including the final partial extent.
    internal IMemoryOwner<byte>? Reserve(object?[] blocks, int first, int count)
    {
        if (length != (long)chunks.Count * Chunk || !TryGrow()) return null;
        var mapping = new Mapping(chunks[^1]);
        try
        {
            for (int i = 0; i < count; i++)
            {
                var record = new Record(length, []);
                blocks[first + i] = record;
                slots.Enqueue((length, new(record)));
                length += PageImage.Extent;
            }
            return mapping;
        }
        catch
        {
            ((IDisposable)mapping).Dispose();
            throw;
        }
    }

    internal const int ExtentsPerChunk = Chunk / PageImage.Extent;

    internal IMemoryOwner<byte> Borrow(Record first, out int start)
    {
        lock (recent)
        {
            start = (int)(first.Offset % Chunk);
            return new Mapping(chunks[(int)(first.Offset / Chunk)]);
        }
    }

    readonly Queue<(long Offset, WeakReference<Record> Owner)> slots = new();
    readonly Dictionary<Record, LinkedListNode<(Record Key, byte[] Data)>> resident = new();
    readonly LinkedList<(Record Key, byte[] Data)> recent = new();
    internal int Capacity => capacity;
    internal bool Active => length != 0;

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

    internal Record Add(byte[] encoded, bool retain = false) =>
        StoreExtent(encoded, retain ? encoded : null);

    // Only the initial capture appends runs. Keep one checksum and one
    // independently reclaimable cache slot per extent even on a single write.
    internal void StoreRun(ReadOnlySpan<byte> bytes, Span<object?> destination)
    {
        const int extent = PageImage.Extent;
        if (bytes.Length != destination.Length * extent) throw new ArgumentException("Incomplete extent run.");
        lock (recent)
        {
            int i = 0;
            while (i < destination.Length && !fileOnly)
            {
                destination[i] = StoreExtent(bytes.Slice(i * extent, extent), null);
                i++;
            }
            if (i == destination.Length) return;
            var file = storage ??= Create(directory);
            file.Position = length - (long)chunks.Count * Chunk;
            file.Write(bytes[(i * extent)..]);
            for (; i < destination.Length; i++)
            {
                var record = new Record(length, SHA256.HashData(bytes.Slice(i * extent, extent)));
                slots.Enqueue((length, new(record)));
                destination[i] = record;
                length += extent;
            }
        }
    }

    Record StoreExtent(ReadOnlySpan<byte> encoded, byte[]? residentCopy)
    {
        lock (recent)
        {
            // A live snapshot (including any reader) holds a strong reference
            // to its records. Bound the work to find a reusable slot per write.
            long offset = length;
            int attempts = Math.Min(8, slots.Count);
            while (attempts-- > 0)
            {
                // Keep the reusable slot at the head until its replacement
                // has been written. A short write may be the last free slot.
                var slot = slots.Peek();
                if (!slot.Owner.TryGetTarget(out _))
                {
                    offset = slot.Offset;
                    break;
                }
                slots.Enqueue(slots.Dequeue());
            }
            if (offset >= (long)chunks.Count * Chunk && !TryGrow()) fileOnly = true;
            long fileStart = (long)chunks.Count * Chunk;
            Record record;
            if (offset < fileStart)
            {
                var view = chunks[(int)(offset / Chunk)];
                view.Position = offset % Chunk;
                view.Write(encoded);
                record = new Record(offset, []);
            }
            else
            {
                var file = storage ??= Create(directory);
                record = new Record(offset, SHA256.HashData(encoded));
                file.Position = offset - fileStart;
                file.Write(encoded);
            }
            if (offset == length) length += PageImage.Extent;
            else slots.Dequeue();
            slots.Enqueue((offset, new(record)));
            if (residentCopy != null) Remember(record, residentCopy);
            return record;
        }
    }

    // A point lookup on a cold mapping only needs one 4 KiB page. Avoid
    // evicting an entire hot extent to read that single record.
    internal ReadOnlyMemory<byte> PointPage(Record record, int start, int count)
    {
        if (record.Hash.Length != 0) return Get(record).AsMemory(start, count);
        byte[]? page = null;
        return MappedPage(record, start, count, ref page);
    }

    ReadOnlyMemory<byte> MappedPage(Record record, int start, int count, ref byte[]? page)
    {
        lock (recent)
        {
            if (resident.TryGetValue(record, out var node)) return node.Value.Data.AsMemory(start, count);
            var view = chunks[(int)(record.Offset / Chunk)];
            view.Position = record.Offset % Chunk + start;
            if (page == null || page.Length != count) page = GC.AllocateUninitializedArray<byte>(count);
            view.ReadExactly(page.AsSpan());
            return page;
        }
    }

    // A forward reader consumes each leaf before moving to the next.
    // Reuse one private extent without evicting hot random-access pages.
    internal sealed class Sequential(bool sparse = false)
    {
        Record? current;
        byte[]? scratch, decoded, mappedPage;

        internal ReadOnlyMemory<byte> Decode(ReadOnlyMemory<byte> page, PageCipher cipher)
        {
            decoded ??= new byte[page.Length];
            page.Span[..16].CopyTo(decoded);
            cipher.Page(page.Span, decoded, false);
            return decoded;
        }

        internal ReadOnlyMemory<byte> Page(ExtentCache cache, Record record, int start, int count)
        {
            // Index ranges can skip most pages in each extent. Only mapped
            // data permits a partial read. Spill records need a full hash check.
            if (sparse && record.Hash.Length == 0)
                return cache.MappedPage(record, start, count, ref mappedPage);
            if (!ReferenceEquals(current, record))
            {
                current = null;
                scratch ??= GC.AllocateUninitializedArray<byte>(PageImage.Extent);
                lock (cache.recent) cache.ReadRecord(record, scratch);
                if (record.Hash.Length != 0 && !Valid(record, scratch))
                    throw new InvalidDataException("Temporary SDF extent changed.");
                current = record;
            }
            return scratch!.AsMemory(start, count);
        }
    }

    // A writer needs its own mutable copy. Read cold extents straight
    // into that buffer without admitting another copy to the reader cache.
    internal void CopyForWrite(Record record, byte[] destination)
    {
        lock (recent)
        {
            if (resident.TryGetValue(record, out var node))
            {
                node.Value.Data.CopyTo(destination, 0);
                return;
            }
            ReadRecord(record, destination);
        }
        if (record.Hash.Length != 0 && !Valid(record, destination))
            throw new InvalidDataException("Temporary SDF extent changed.");
    }

    internal byte[] Get(Record record)
    {
        lock (recent)
        {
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
            ReadRecord(record, bytes);
            if (record.Hash.Length != 0 && !Valid(record, bytes)) throw new InvalidDataException("Temporary SDF extent changed.");
            Remember(record, bytes);
            return bytes;
        }
    }

    void ReadRecord(Record record, byte[] bytes)
    {
        if (record.Hash.Length == 0)
        {
            var view = chunks[(int)(record.Offset / Chunk)];
            view.Position = record.Offset % Chunk;
            view.ReadExactly(bytes.AsSpan());
            return;
        }
        storage!.Position = record.Offset - (long)chunks.Count * Chunk;
        storage.ReadExactly(bytes);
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
                    cache.ReadRecord(record, data[i]);
                    if (record.Hash.Length == 0)
                    {
                        pending[i] = null;
                        continue;
                    }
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

    public void Dispose()
    {
        foreach (var view in chunks) view.Dispose();
        Interlocked.Add(ref allocated, -chunks.Count);
        chunks.Clear();
        storage?.Dispose();
    }
}
