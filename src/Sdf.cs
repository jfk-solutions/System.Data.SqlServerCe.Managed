using static System.Buffers.Binary.BinaryPrimitives;
using System.Text;

namespace System.Data.SqlServerCe;

internal sealed class Sdf
{
    const int Size = 4096;
    const int Mask = 0xfffff;
    readonly Dictionary<int, byte[]> pages = new();
    readonly Dictionary<int, int> offsets = new();
    readonly List<byte[]> catalog = new();
    internal readonly byte[] Image;

    internal static byte[] Empty(int locale)
    {
        // CE 4 starts with one 64 KiB extent. Pages 5 through 15 are free.
        var image = new byte[16 * Size];
        void Initialize(int physical, int logical, int kind, params (int Offset, int Value)[] fields)
        {
            var page = new byte[Size];
            WriteInt32LittleEndian(page.AsSpan(4), kind << 20 | logical);
            foreach (var (offset, value) in fields)
                WriteInt32LittleEndian(page.AsSpan(offset), value);
            WriteUInt32LittleEndian(page, Checksum(page));
            page.CopyTo(image, physical * Size);
        }

        // Format version, initial counters, locale, root address and CE 4 defaults.
        Initialize(0, 0, 0, (0x10, 4_000_000), (0x14, 1), (0x18, 1), (0x20, 1),
            (0x28, locale), (0x2c, 1), (0x30, 4), (0x34, 0x122ac),
            (0x40, 0x3f), (0x44, 0x24a), (0x48, 0x040a000f),
            (0xac, 0x60502), (0xb0, 1), (0xc0, 1), (0x224, 1));
        Initialize(1, 1, 1, (16, 2), (4088, 1));
        Initialize(2, 2, 2, (16, 3 | (4 << 20)), (4088, 2));
        Initialize(3, 1027, 3); // __SysObjects table
        Initialize(4, 1028, 6, (16, 1027)); // catalog index
        return image;
    }

    internal Sdf(byte[] image)
    {
        Image = image;
        if (image.Length < Size || image.Length % Size != 0)
            throw new InvalidDataException("Invalid SDF length.");
        var header = Load(0, 0, 0);
        if (Int(header, 16) != 0x003d0900 || Int(header, 48) != 4)
            throw new NotSupportedException("Expected a plain SQL CE 4.0 database.");

        var root = Load(1, Int(header, 44) & Mask, 1);
        for (int i = 0; i < 1025; i++)
        {
            int address = Address(root, i);
            if (address == 0) continue;
            var map = Load(i + 2, address, 2);
            for (int j = 0; j < 1527; j++)
            {
                int physical = Address(map, j);
                if (physical != 0) Load(1027 + i * 1527 + j, physical);
            }
        }
        foreach (var page in Leaves(1027))
            catalog.AddRange(Records(page));
        if (catalog.Any(r => r.Length < 93 || Int(r, 4) != 38))
            throw new NotSupportedException("Unsupported catalog layout.");
    }

    static int Address(byte[] map, int slot) =>
        (int)(ReadUInt64LittleEndian(map.AsSpan(16 + slot / 3 * 8)) >> (slot % 3 * 20)) & Mask;

    byte[] Load(int id, int physical, int? type = null)
    {
        if (physical >= Image.Length / Size)
            throw new InvalidDataException("Page outside file.");
        int offset = physical * Size;
        byte[] page = Image.AsSpan(offset, Size).ToArray();
        int tag = Int(page, 4);
        if ((tag & Mask) != id || (type.HasValue && tag >> 20 != type) ||
            ReadUInt32LittleEndian(page) != Checksum(page))
            throw new InvalidDataException($"Invalid SDF page {id} at {physical}.");
        offsets.Add(id, offset);
        pages.Add(id, page);
        return page;
    }

    static uint Checksum(byte[] page)
    {
        ulong first = 0, second = 0;
        for (int i = 4; i < Size; i += 2)
        {
            first += ReadUInt16LittleEndian(page.AsSpan(i));
            second += first;
        }
        return (uint)((first % 65535) * 65535 + second % 65535);
    }

    static int Int(byte[] b, int i) => ReadInt32LittleEndian(b.AsSpan(i));
    static int Short(byte[] b, int i) => ReadUInt16LittleEndian(b.AsSpan(i));

    IEnumerable<byte[]> Leaves(int owner) =>
        pages.Values.Where(p => Int(p, 4) >> 20 == 4 && Int(p, 16) == owner);

    static List<byte[]> Records(byte[] page)
    {
        int count = Int(page, 20) & 4095;
        int limit = Size - count * 4;
        if (limit < 24) throw new InvalidDataException("Invalid slot count.");
        var rows = new List<byte[]>();
        for (int i = 0; i < count; i++)
        {
            int slot = Int(page, Size - 4 * (i + 1));
            if ((slot >> 24 & 1) != 0) continue;
            int start = 24 + (slot & 4095);
            int length = slot >> 12 & 4095;
            if (length < 8 || start + length > limit)
                throw new InvalidDataException("Invalid record bounds.");
            if (slot >> 24 != 2 || Int(page, start) != 0)
                throw new NotSupportedException("Chained records are not supported.");
            rows.Add(page[start..(start + length)]);
        }
        return rows;
    }

    static string Name(byte[] r, int index)
    {
        int start = 93 + (Short(r, 73 + index * 2) & 0x7fff);
        int end = 93 + (Short(r, 75 + index * 2) & 0x7fff);
        if (start >= end || end > r.Length) throw new InvalidDataException("Invalid catalog name.");
        return ((Short(r, 73 + index * 2) & 0x8000) != 0 ? Encoding.Latin1 : Encoding.Unicode)
            .GetString(r, start, end - start).TrimEnd('\0');
    }

    internal Heap Table(string name, bool write)
    {
        bool Matches(string other) => string.Equals(name, other, StringComparison.OrdinalIgnoreCase);
        var table = catalog.Single(r => Short(r, 15) == 1 && Matches(Name(r, 1)));
        int owner = Int(table, 31);
        var columns = catalog.Where(r => Short(r, 15) == 4 && Matches(Name(r, 0)))
            .OrderBy(r => Short(r, 29))
            .Select(r => new Column(Name(r, 1), Short(r, 27), Short(r, 47), Short(r, 53),
                (r[13] & 16) != 0)).ToArray();
        var leaves = Leaves(owner).ToArray();
        if (write && (leaves.Length != 1 || catalog.Any(r => Short(r, 15) is not (1 or 4)
            || Short(r, 15) == 4 && Short(r, 51) != 1000)))
            throw new NotSupportedException("Writes require a single-page heap and a plain catalog without indexes or constraints.");
        return new Heap(columns, leaves.SelectMany(Records).ToList(), write ? leaves.Single() : null);
    }

    internal void Save(Heap heap)
    {
        var page = heap.Page ?? throw new InvalidOperationException();
        int end = Size - 4 * heap.Rows.Count;
        if (24 + heap.Rows.Sum(r => r.Length) > end)
            throw new NotSupportedException("The update requires page allocation.");
        Array.Clear(page, 24, Size - 24);
        int used = 0, slot = Size;
        foreach (var record in heap.Rows)
        {
            record.CopyTo(page, 24 + used);
            slot -= 4;
            WriteInt32LittleEndian(page.AsSpan(slot), 2 << 24 | record.Length << 12 | used);
            used += record.Length;
        }
        WriteInt32LittleEndian(page.AsSpan(20), used << 12 | heap.Rows.Count);
        WriteUInt32LittleEndian(page, Checksum(page));
        page.CopyTo(Image, offsets[Int(page, 4) & Mask]);
    }
}
