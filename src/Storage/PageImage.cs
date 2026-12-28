using System.Buffers;

namespace System.Data.SqlServerCe;

// Physical page numbers stay within CE's 20-bit address space. Only file
// lengths and stream positions are byte counts that can exceed Int32.MaxValue.
internal sealed class PageImage
{
    const int Size = 4096;
    internal const int Extent = 16 * Size;
    static readonly byte[] Zero = new byte[Extent];
    internal ExtentCache? Cache { get; private set; }
    // Unread slots refer to the input. A read-only session can leave entire
    // extents outside the active maps unread until a writer attaches.
    object?[] blocks;
    // A read can lend a span or memory beyond the next cache eviction.
    // Only private blocks that have never been lent may be recycled.
    enum Ownership : byte { Shared, Private, Lent }
    Ownership[] ownership;
    Queue<int>? dirty;
    internal bool WriteFailed { get; private set; }
    internal long Length { get; private set; }

    internal PageImage(long length)
    {
        if (length < 0 || length > (1L << 20) * Size || length % Size != 0)
            throw new InvalidDataException("Invalid SDF length.");
        Length = length;
        blocks = new object[(length + Extent - 1) / Extent];
        ownership = new Ownership[blocks.Length];
    }

    int loaded;
    InitialRead? opening;

    // Only the first session can borrow direct spans during validation.
    // The persistent snapshot retains record addresses after this scope.
    internal IDisposable? CaptureMappedInput(bool checkPages, bool reserve)
    {
        if (Cache == null || Cache.Active || blocks.Length < 2 || blocks[1] is not FileStream stream ||
            Length <= (long)Cache.Capacity * Extent) return null;
        var read = new InitialRead(this);
        try
        {
            int complete = reserve ? (int)(Length / Extent) : 0, reserved = 0;
            for (int first = 1; first < complete; first += ExtentCache.ExtentsPerChunk)
            {
                int count = Math.Min(complete - first, ExtentCache.ExtentsPerChunk);
                var owner = Cache.Reserve(blocks, first, count);
                if (owner == null) break;
                read.Chunks.Add(owner);
                reserved += count;
            }
            read.Load(stream, reserved, checkPages);
            loaded += reserved;
            return opening = read;
        }
        catch
        {
            read.Dispose();
            throw;
        }
    }

    internal readonly record struct CheckedPage(int Tag, int Owner, int Heads);

    // Only the complete extents after the first one were filled by Load.
    // The unused prefix and tail of a pooled array may contain stale entries.
    internal CheckedPage Prechecked(int physical) => opening is { Checked: { } valid } read &&
        physical >= Extent / Size && physical < read.MappedEnd ? valid[physical] : default;

    internal void ActiveMap(byte[] map)
    {
        if (opening is { } read && read.MappedEnd < Length / Size)
            read.Map = map;
    }

    sealed class InitialRead(PageImage image) : IDisposable
    {
        internal readonly List<IMemoryOwner<byte>> Chunks = new(16);
        internal CheckedPage[]? Checked;
        internal int MappedEnd;
        int current = -1;
        byte[]? scratch;
        internal byte[]? Map;
        bool[]? active;
        byte[]? batch;
        int firstBlock, pastBlock;

        // Only use addresses from maps already loaded and validated. In
        // particular a read-only open must not fetch gaps between live extents.
        int RunEnd(int index, FileStream input)
        {
            if (Map != null)
            {
                active ??= new bool[image.blocks.Length];
                for (int slot = 0; slot < 1527; slot++)
                {
                    int block = Sdf.Address(Map, slot) / (Extent / Size);
                    if ((uint)block < active.Length) active[block] = true;
                }
                Map = null;
            }
            int end = index + 1;
            if (active != null)
                while (end < active.Length && end - index < BatchSize &&
                       active[end] && image.blocks[end] == input) end++;
            return end;
        }

        // Only the synchronous map walk borrows this span. The cache owns
        // a separate copy before the next extent can overwrite scratch.
        internal ReadOnlySpan<byte> Page(int physical)
        {
            if (physical < MappedEnd)
            {
                const int chunk = ExtentCache.ExtentsPerChunk * Extent;
                int offset = (physical - Extent / Size) * Size;
                return Chunks[offset / chunk].Memory.Span.Slice(offset % chunk, Size);
            }
            int index = physical / (Extent / Size);
            if (index >= firstBlock && index < pastBlock)
                return batch.AsSpan((index - firstBlock) * Extent + Within(physical), Size);
            if (current == index) return scratch.AsSpan(Within(physical), Size);
            if (image.blocks[index] is FileStream input && image.loaded >= image.Cache!.Capacity)
            {
                int end = RunEnd(index, input);
                if (end - index >= 4)
                {
                    batch ??= ArrayPool<byte>.Shared.Rent(BatchSize * Extent);
                    image.CaptureBatch(input, index, end, batch);
                    firstBlock = index;
                    pastBlock = end;
                    return batch.AsSpan(Within(physical), Size);
                }
                current = -1;
                var data = image.Capture(index, input, ref scratch, false);
                if (data == scratch) current = index;
                return data.AsSpan(Within(physical), Size);
            }
            return image.Block(physical).AsSpan(Within(physical), Size);
        }

        internal void Load(FileStream stream, int count, bool checkPages)
        {
            MappedEnd = (count + 1) * (Extent / Size);
            if (count == 0) return;
            var handle = stream.SafeFileHandle;
            const int chunk = ExtentCache.ExtentsPerChunk * Extent;
            if (checkPages && Chunks.Count >= 2 && Environment.ProcessorCount > 1)
                Checked = ArrayPool<CheckedPage>.Shared.Rent(MappedEnd);

            void ReadChunk(int i)
            {
                int offset = i * chunk + Extent;
                var bytes = Chunks[i].Memory.Span[..Math.Min(chunk, count * Extent - i * chunk)];
                // Windows serializes synchronous reads on one handle. Fault in
                // the private destination pages on the workers before each read.
                if (Checked != null && OperatingSystem.IsWindows())
                    for (int p = 0; p < bytes.Length; p += Environment.SystemPageSize) bytes[p] = 0;
                for (int done = 0; done < bytes.Length;)
                {
                    int n = RandomAccess.Read(handle, bytes[done..], offset + done);
                    if (n == 0) throw new EndOfStreamException();
                    done += n;
                }
                if (Checked == null) return;
                // Only cache successful checks. The map walk still verifies
                // identity, type and every active page outside this range.
                for (int j = 0; j < bytes.Length; j += Size)
                    Checked[(offset + j) / Size] = Sdf.CheckPage(bytes.Slice(j, Size));
            }

            if (Checked == null)
                for (int i = 0; i < Chunks.Count; i++) ReadChunk(i);
            else
            {
                var options = new ParallelOptions { MaxDegreeOfParallelism = 4, TaskScheduler = TaskScheduler.Default };
                try { Parallel.For(0, Chunks.Count, options, ReadChunk); }
                catch (AggregateException e)
                {
                    // Preserve the loader's IOException contract for failed reads.
                    System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerExceptions[0]).Throw();
                }
            }
        }

        public void Dispose()
        {
            image.opening = null;
            if (batch != null)
            {
                ArrayPool<byte>.Shared.Return(batch, clearArray: true);
                batch = null;
            }
            if (Checked != null)
            {
                ArrayPool<CheckedPage>.Shared.Return(Checked);
                Checked = null;
            }
            foreach (var owner in Chunks) owner.Dispose();
        }
    }

    // During the initial connection open, the map walk loads active extents
    // directly into the cache. Writers also capture gaps for exact conflict
    // checks before the initial handle can change.
    internal static PageImage BeginRead(FileStream stream, SqlCeConnectionStringBuilder options)
    {
        var image = new PageImage(stream.Length)
        {
            Cache = new ExtentCache(options.MaxBufferSize / 64, options.TempFilePath)
        };
        Array.Fill(image.blocks, stream);
        return image;
    }

    internal static PageImage Read(FileStream stream, SqlCeConnectionStringBuilder options)
    {
        var image = BeginRead(stream, options);
        try
        {
            image.FinishRead();
            return image;
        }
        catch
        {
            image.Cache!.Dispose();
            throw;
        }
    }

    // The map walk has already visited every active page. Complete a private
    // block directory while readers keep using the validated extents. A failed
    // read or cache spill must leave the published directory intact for retry.
    internal void CompleteForWriter()
    {
        if (!Array.Exists(blocks, static block => block is FileStream)) return;
        var copy = new PageImage(Length) { Cache = Cache, loaded = loaded };
        Array.Copy(blocks, copy.blocks, blocks.Length);
        copy.FinishRead();
        loaded = copy.loaded;
        Volatile.Write(ref blocks, copy.blocks);
    }

    const int BatchSize = 16;

    void CaptureBatch(FileStream input, int i, int end, byte[] batch)
    {
        long offset = (long)i * Extent;
        int count = (int)Math.Min(Length - offset, (end - i) * Extent);
        if (input.Position != offset) input.Position = offset;
        input.ReadExactly(batch.AsSpan(0, count));
        batch.AsSpan(count, (end - i) * Extent - count).Clear();
        for (int slot = i; slot < end; slot++)
        {
            var bytes = batch.AsSpan((slot - i) * Extent, Extent);
            if (!bytes.ContainsAnyExcept((byte)0)) blocks[slot] = null;
            else if (!SpillOnLoad()) blocks[slot] = bytes.ToArray();
            else
            {
                int first = slot;
                while (slot + 1 < end && batch.AsSpan((slot + 1 - i) * Extent, Extent).ContainsAnyExcept((byte)0))
                    slot++;
                int run = slot - first + 1;
                loaded += run - 1;
                Cache!.StoreRun(batch.AsSpan((first - i) * Extent, run * Extent), blocks.AsSpan(first, run));
            }
        }
    }

    internal void FinishRead()
    {
        // Consecutive gaps can span most of a sparsely populated database.
        // Capture their bytes for conflict detection without an I/O per extent.
        byte[]? spare = null, batch = null;
        try
        {
            for (int i = 0; i < blocks.Length; i++)
            {
                if (blocks[i] is not FileStream input) continue;
                int end = i + 1;
                while (end < blocks.Length && end - i < BatchSize && blocks[end] == input) end++;
                if (end - i < 4)
                {
                    Capture(i, input, ref spare, false);
                    continue;
                }

                batch ??= ArrayPool<byte>.Shared.Rent(Math.Min(blocks.Length - i, BatchSize) * Extent);
                CaptureBatch(input, i, end, batch);
                i = end - 1;
            }
        }
        finally
        {
            if (batch != null) ArrayPool<byte>.Shared.Return(batch, clearArray: true);
        }
    }

    byte[] Load(int index, FileStream input)
    {
        byte[]? spare = null;
        return Capture(index, input, ref spare, true);
    }

    byte[] Capture(int index, FileStream input, ref byte[]? spare, bool active)
    {
        long offset = (long)index * Extent;
        int count = (int)Math.Min(Extent, Length - offset);
        byte[] data = spare ??= new byte[Extent];
        if (input.Position != offset) input.Position = offset;
        input.ReadExactly(data.AsSpan(0, count));
        if (!data.AsSpan(0, count).ContainsAnyExcept((byte)0))
        {
            blocks[index] = null;
            return Zero;
        }
        if (SpillOnLoad())
        {
            data.AsSpan(count).Clear();
            blocks[index] = Cache!.Add(data, active);
            if (active) spare = null;
        }
        else
        {
            blocks[index] = data;
            spare = null;
        }
        return data;
    }

    bool SpillOnLoad()
    {
        if (++loaded <= Cache!.Capacity) return false;
        if (loaded == Cache.Capacity + 1) Seal(force: true);
        return true;
    }

    byte[]? Spill(int index)
    {
        var data = (byte[])blocks[index]!;
        blocks[index] = data.AsSpan().ContainsAnyExcept((byte)0) ? Cache!.Add(data) : null;
        bool reusable = ownership[index] == Ownership.Private;
        ownership[index] = Ownership.Shared;
        return reusable ? data : null;
    }

    // Only private images can be sealed. A failed publication can retry
    // because each detached block remains readable at its original address.
    internal void Seal(bool force = false)
    {
        RequireWritable();
        if (Cache == null) return;
        if (!force && !Cache.Active &&
            (blocks.Length <= Cache.Capacity || blocks.Count(block => block != null) <= Cache.Capacity)) return;
        dirty = null;
        for (int i = 0; i < blocks.Length; i++)
            if (blocks[i] is byte[]) Spill(i);
    }

    // A fork can outlive either generation. The first subsequent write on
    // either side must detach that extent, including after a failed commit.
    internal PageImage Fork() => Fork(Length);

    internal PageImage Fork(long length)
    {
        RequireWritable();
        if (length > Length) throw new ArgumentOutOfRangeException(nameof(length));
        var copy = new PageImage(length) { Cache = Cache };
        Array.Copy(blocks, copy.blocks, copy.blocks.Length);
        dirty = null;
        Array.Clear(ownership);
        return copy;
    }

    internal void Grow(long length)
    {
        if (length <= Length) return;
        if (length > (1L << 20) * Size) throw new NotSupportedException("SDF page limit reached.");
        int count = (int)((length + Extent - 1) / Extent);
        if (blocks.Length < count)
        {
            int capacity = Math.Max(count, blocks.Length * 2);
            Array.Resize(ref blocks, capacity);
            Array.Resize(ref ownership, capacity);
        }
        Length = length;
    }

    // Published images only share immutable arrays or immutable cache
    // records. Callers must separately exclude per-page replacements.
    internal bool SharesExtent(PageImage other, int physical) =>
        ReferenceEquals(blocks[physical / 16], other.blocks[physical / 16]);

    internal byte[] Block(int physical)
    {
        int i = physical / 16;
        if (blocks[i] is byte[] bytes)
        {
            if (ownership[i] == Ownership.Private) ownership[i] = Ownership.Lent;
            return bytes;
        }
        return blocks[i] switch
        {
            null => Zero,
            ExtentCache.Record record => Cache!.Get(record),
            FileStream input => Load(i, input),
            _ => throw new InvalidOperationException()
        };
    }

    internal ReadOnlyMemory<byte> ScanPage(int physical, ExtentCache.Sequential scan) =>
        blocks[physical / 16] is ExtentCache.Record record
            ? scan.Page(Cache!, record, Within(physical), Size)
            : Block(physical).AsMemory(Within(physical), Size);

    internal ReadOnlyMemory<byte> PointPage(int physical) =>
        blocks[physical / 16] is ExtentCache.Record record
            ? Cache!.PointPage(record, Within(physical), Size)
            : Block(physical).AsMemory(Within(physical), Size);

    // A sparse commit only compares a few pages. Borrow the mapped bytes
    // for the comparison without promoting the whole extent to the LRU.
    internal bool MatchesPage(int physical, ReadOnlySpan<byte> expected)
    {
        if (blocks[physical / 16] is not ExtentCache.Record { Hash.Length: 0 } record)
            return expected.SequenceEqual(ReadPage(physical));
        using var owner = Cache!.Borrow(record, out int offset);
        return expected.SequenceEqual(owner.Memory.Span.Slice(offset + Within(physical), Size));
    }

    internal static int Within(int physical) => physical % 16 * Size;
    internal ReadOnlySpan<byte> ReadPage(int physical)
    {
        if (opening != null && physical >= Extent / Size) return opening.Page(physical);
        return Block(physical).AsSpan(Within(physical), Size);
    }

    void RequireWritable()
    {
        if (WriteFailed) throw new InvalidOperationException("Temporary storage failed. Roll back the transaction.");
    }

    internal Span<byte> WritePage(int physical)
    {
        RequireWritable();
        int i = physical / 16;
        if ((uint)physical >= Length / Size) throw new InvalidDataException("Page outside file.");
        if (ownership[i] == Ownership.Shared)
        {
            try
            {
                // A caller finishes writing before requesting its next span.
                // Keep one bounded window of dirty extents per working image.
                byte[]? spare = null;
                if (Cache != null)
                {
                    dirty ??= new();
                    if (dirty.Count == Cache.Capacity) spare = Spill(dirty.Dequeue());
                    dirty.Enqueue(i);
                }
                // Spill copied the entire old extent to the backing store.
                // Initialize all sixteen pages, including any unwritten gaps.
                if (blocks[i] == null)
                {
                    if (spare != null) Array.Clear(spare);
                    else spare = new byte[Extent];
                }
                else
                {
                    spare ??= GC.AllocateUninitializedArray<byte>(Extent);
                    if (blocks[i] is ExtentCache.Record record) Cache!.CopyForWrite(record, spare);
                    else Block(physical).CopyTo(spare, 0);
                }
                blocks[i] = spare;
                ownership[i] = Ownership.Private;
            }
            catch
            {
                // A statement may already have changed allocation maps.
                // Never publish that partial generation after an I/O failure.
                WriteFailed = true;
                throw;
            }
        }
        return ((byte[])blocks[i]!).AsSpan(Within(physical), Size);
    }

    // Each segment is valid only until the next MoveNext.
    internal IEnumerable<ReadOnlyMemory<byte>> Segments(int start, int end, ExtentCache.Scan? scan)
    {
        while (start < end)
        {
            // Adjacent anonymous extents can be staged or compared directly
            // without copying them through the spill reader or its LRU.
            int index = start / 16;
            if (blocks[index] is ExtentCache.Record { Hash.Length: 0 } record)
            {
                using var owner = Cache!.Borrow(record, out int offset);
                int run = 1;
                while ((index + run) * 16 < end && offset + run * Extent < owner.Memory.Length &&
                    blocks[index + run] is ExtentCache.Record { Hash.Length: 0 } next &&
                    next.Offset == record.Offset + run * Extent) run++;
                int stop = Math.Min(end, (index + run) * 16);
                yield return owner.Memory.Slice(offset + Within(start), (stop - start) * Size);
                start = stop;
                continue;
            }
            if (scan != null && start % 16 == 0 && end - start >= 64)
            {
                int first = start / 16, n = 0;
                int limit = Math.Min(ExtentCache.Scan.Width, (end - start) / 16);
                while (n < limit && blocks[first + n] is ExtentCache.Record) n++;
                if (n >= 4)
                {
                    scan.Load(blocks, first, n);
                    for (int i = 0; i < n; i++) yield return scan[i];
                    start += n * 16;
                    continue;
                }
            }
            int count = Math.Min(16 - start % 16, end - start);
            yield return Block(start).AsMemory(Within(start), count * Size);
            start += count;
        }
    }
}
