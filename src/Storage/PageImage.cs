namespace System.Data.SqlServerCe;

// Physical page numbers stay within CE's 20-bit address space. Only file
// lengths and stream positions are byte counts that can exceed Int32.MaxValue.
internal sealed class PageImage
{
    const int Size = 4096;
    const int Extent = 16 * Size;
    static readonly byte[] Zero = new byte[Extent];
    byte[]?[] blocks;
    bool[] owned;
    internal long Length { get; private set; }

    internal PageImage(long length)
    {
        if (length < 0 || length > (1L << 20) * Size || length % Size != 0)
            throw new InvalidDataException("Invalid SDF length.");
        Length = length;
        blocks = new byte[(length + Extent - 1) / Extent][];
        owned = new bool[blocks.Length];
    }

    internal static PageImage Read(Stream stream)
    {
        var image = new PageImage(stream.Length);
        byte[]? buffer = null;
        for (int i = 0; i < image.blocks.Length; i++)
        {
            buffer ??= new byte[Extent];
            var bytes = buffer.AsSpan(0, (int)Math.Min(Extent, image.Length - (long)i * Extent));
            stream.ReadExactly(bytes);
            if (!bytes.ContainsAnyExcept((byte)0)) continue;
            image.blocks[i] = buffer;
            image.owned[i] = true;
            buffer = null;
        }
        return image;
    }

    // A fork can outlive either generation. The first subsequent write on
    // either side must detach that extent, including after a failed commit.
    internal PageImage Fork()
    {
        var copy = new PageImage(Length);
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

    internal byte[] Block(int physical) => blocks[physical / 16] ?? Zero;
    internal static int Within(int physical) => physical % 16 * Size;
    internal ReadOnlySpan<byte> ReadPage(int physical) => Block(physical).AsSpan(Within(physical), Size);

    internal Span<byte> WritePage(int physical)
    {
        int i = physical / 16;
        if ((uint)physical >= Length / Size) throw new InvalidDataException("Page outside file.");
        if (!owned[i])
        {
            blocks[i] = blocks[i] is { } bytes ? (byte[])bytes.Clone() : new byte[Extent];
            owned[i] = true;
        }
        return blocks[i].AsSpan(Within(physical), Size);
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
