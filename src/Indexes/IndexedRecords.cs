using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A table-direct reader needs only the physical pointer. Updatable and
    // sensitive result sets also need the heap ordinal for a stable bookmark.
    // Count row heads without copying payloads or indexing every slot.
    readonly record struct PageStart(int Ordinal, bool Dense);

    Dictionary<int, PageStart> PageOrdinals(int owner, int? through = null)
    {
        var starts = new Dictionary<int, PageStart>();
        int ordinal = 0;
        foreach (var memory in pages.ReadLeaves(owner))
        {
            var page = memory.Span;
            int first = ordinal;
            int count = SlotCount(page);
            for (int i = 0; i < count; i++)
                if (page[Size - 1 - 4 * i] == 2) ordinal++;
            int id = Int(page, 4) & Mask;
            starts.Add(id, new(first, ordinal - first == count));
            if (id == through) break;
        }
        return starts;
    }

    int RecordOrdinal(Dictionary<int, PageStart> starts, int pointer)
    {
        int id = pointer >>> 12, index = pointer & 4095;
        var start = starts[id];
        if (start.Dense) return start.Ordinal + index;
        var page = pages.Read(id);
        int ordinal = start.Ordinal;
        for (int i = 0; i < index; i++)
            if (page[Size - 1 - 4 * i] == 2) ordinal++;
        return ordinal;
    }

    static int SlotCount(ReadOnlySpan<byte> page)
    {
        int count = Int(page, 20) & 4095;
        if (Size - count * 4 < 24) throw new InvalidDataException("Invalid slot count.");
        return count;
    }

    ReadOnlySpan<byte> RecordPart(int owner, int pointer, bool head, bool point = false)
    {
        int id = pointer >>> 12, index = pointer & 4095;
        var page = pages.Read(id, point);
        if (page.IsEmpty || Int(page, 4) >> 20 != 4 || (Int(page, 16) & Mask) != owner)
            throw new InvalidDataException("Invalid record page or owner.");
        int count = SlotCount(page);
        if (index >= count) throw new InvalidDataException("Invalid record slot.");
        int slot = Int(page, Size - 4 * (index + 1));
        int start = 24 + (slot & 4095), length = (slot >> 12) & 4095;
        if ((slot >>> 24) != (head ? 2 : 0) || length < 4 || start + length > Size - count * 4)
            throw new InvalidDataException("Invalid record bounds or flags.");
        return page.Slice(start, length);
    }

    byte[] IndexedRecord(int owner, int pointer, bool point = false)
    {
        var head = RecordPart(owner, pointer, true, point);
        int next = ReadInt32LittleEndian(head);
        if (next == 0) return head.ToArray();
        using var row = new MemoryStream();
        row.Write(head);
        var visited = new HashSet<int>();
        while (next != 0)
        {
            var part = RecordPart(owner, next, false);
            if (!visited.Add(next) || row.Length + part.Length - 4 > 65536)
                throw new InvalidDataException("Broken or cyclic record chain.");
            row.Write(part[4..]);
            next = ReadInt32LittleEndian(part);
        }
        var result = row.ToArray();
        Array.Clear(result, 0, 4);
        return result;
    }
}
