namespace System.Data.SqlServerCe;

// Physical page numbers stay within CE's 20-bit address space. Only file
// lengths and stream positions are byte counts that can exceed Int32.MaxValue.
internal sealed class PageImage
{
    const int Size = 4096;
    internal const int Extent = 16 * Size;
    static readonly byte[] Zero = new byte[Extent];
    internal ExtentCache? Cache { get; private set; }
    // During open, unread slots refer to the input. After open each slot is
    // null for a zero extent, a byte array or a shared immutable cache record.
    object?[] blocks;
    bool[] owned;
    internal long Length { get; private set; }

    internal PageImage(long length)
    {
        if (length < 0 || length > (1L << 20) * Size || length % Size != 0)
            throw new InvalidDataException("Invalid SDF length.");
        Length = length;
        blocks = new object[(length + Extent - 1) / Extent];
        owned = new bool[blocks.Length];
    }

    int loaded;

    // During the initial connection open, the map walk loads active extents
    // directly into the cache. FinishRead captures all gaps for exact conflict
    // checks before any reader can see the snapshot or the handle can change.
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

    internal void FinishRead()
    {
        byte[]? spare = null;
        for (int i = 0; i < blocks.Length; i++)
            if (blocks[i] is FileStream input)
                Capture(i, input, ref spare, false);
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
        if (++loaded > Cache!.Capacity)
        {
            if (loaded == Cache.Capacity + 1) Seal(force: true);
            data.AsSpan(count).Clear();
            blocks[index] = Cache.Add(data, active);
            if (active) spare = null;
        }
        else
        {
            blocks[index] = data;
            spare = null;
        }
        return data;
    }

    // Called on a private generation before publication, never on a reader's
    // mutable working copy. A failed write can detach again on retry.
    internal void Seal(bool force = false)
    {
        if (Cache == null) return;
        if (!force && !Cache.Active &&
            (blocks.Length <= Cache.Capacity || blocks.Count(block => block != null) <= Cache.Capacity)) return;
        for (int i = 0; i < blocks.Length; i++)
        {
            if (blocks[i] is not byte[] data) continue;
            blocks[i] = data.AsSpan().ContainsAnyExcept((byte)0) ? Cache.Add(data) : null;
            owned[i] = false;
        }
    }

    // A fork can outlive either generation. The first subsequent write on
    // either side must detach that extent, including after a failed commit.
    internal PageImage Fork()
    {
        var copy = new PageImage(Length) { Cache = Cache };
        Array.Copy(blocks, copy.blocks, copy.blocks.Length);
        Array.Clear(owned);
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
            Array.Resize(ref owned, capacity);
        }
        Length = length;
    }

    internal byte[] Block(int physical) => blocks[physical / 16] switch
    {
        null => Zero,
        byte[] bytes => bytes,
        ExtentCache.Record record => Cache!.Get(record),
        FileStream input => Load(physical / 16, input),
        _ => throw new InvalidOperationException()
    };
    internal static int Within(int physical) => physical % 16 * Size;
    internal ReadOnlySpan<byte> ReadPage(int physical) => Block(physical).AsSpan(Within(physical), Size);

    internal Span<byte> WritePage(int physical)
    {
        int i = physical / 16;
        if ((uint)physical >= Length / Size) throw new InvalidDataException("Page outside file.");
        if (!owned[i])
        {
            blocks[i] = (byte[])Block(physical).Clone();
            owned[i] = true;
        }
        return ((byte[])blocks[i]!).AsSpan(Within(physical), Size);
    }

    internal IEnumerable<ReadOnlyMemory<byte>> Segments(int start, int end)
    {
        while (start < end)
        {
            int count = Math.Min(16 - start % 16, end - start);
            yield return Block(start).AsMemory(Within(start), count * Size);
            start += count;
        }
    }
}
