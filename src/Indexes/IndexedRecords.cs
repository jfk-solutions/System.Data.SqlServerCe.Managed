using System.Numerics;
using System.Runtime.InteropServices;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // A table-direct reader needs only the physical pointer. Updatable and
    // sensitive result sets also need the heap ordinal for a stable bookmark.
    // Count row heads without copying payloads or indexing every slot.
    readonly record struct PageStart(int Ordinal, bool Dense);

    static int CountHeads(ReadOnlySpan<byte> page, int count)
    {
        int heads = 0;
        if (Vector.IsHardwareAccelerated && BitConverter.IsLittleEndian && count >= Vector<uint>.Count)
        {
            var slots = MemoryMarshal.Cast<byte, uint>(page[(Size - count * 4)..]);
            var totals = Vector<uint>.Zero;
            while (count >= Vector<uint>.Count)
            {
                var flags = new Vector<uint>(slots) >>> 24;
                totals -= Vector.Equals(flags, new Vector<uint>(2));
                slots = slots[Vector<uint>.Count..];
                count -= Vector<uint>.Count;
            }
            heads = (int)Vector.Sum(totals);
        }
        for (int i = 0; i < count; i++)
            if (page[Size - 1 - 4 * i] == 2) heads++;
        return heads;
    }

    Dictionary<int, PageStart> PageOrdinals(int owner)
    {
        var starts = new Dictionary<int, PageStart>();
        int ordinal = 0;
        foreach (var memory in pages.ReadLeaves(owner))
        {
            var page = memory.Span;
            int first = ordinal;
            int count = SlotCount(page);
            ordinal += CountHeads(page, count);
            int id = Int(page, 4) & Mask;
            starts.Add(id, new(first, ordinal - first == count));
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

    ReadOnlySpan<byte> RecordPart(int owner, int pointer, bool head, bool point = false) =>
        RecordPart(pages.Read(pointer >>> 12, point), owner, pointer & 4095, head);

    static ReadOnlySpan<byte> RecordPart(ReadOnlySpan<byte> page, int owner, int index, bool head)
    {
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

    // The scan already owns the head page. A separate buffer for tails
    // keeps that page valid for the remaining slots, including encrypted pages.
    // Consume the returned bytes before assembling the next record.
    sealed class RecordChain(bool scan = true)
    {
        readonly ExtentCache.Sequential? tails = scan ? new(sparse: true) : null;
        readonly HashSet<int> visited = [];
        readonly MemoryStream row = new();

        internal ReadOnlySpan<byte> Assemble(Sdf db, int owner, ReadOnlySpan<byte> head)
        {
            visited.Clear();
            row.SetLength(0);
            row.Write(head);
            int next = Int(head, 0);
            while (next != 0)
            {
                int id = next >>> 12;
                if (!visited.Add(next) || !db.pages.ContainsKey(id))
                    throw new InvalidDataException("Broken or cyclic record chain.");
                var part = tails == null ? db.RecordPart(owner, next, false)
                    : RecordPart(db.pages.ReadPage(id, tails).Span, owner, next & 4095, false);
                if (row.Length + part.Length - 4 > 65536)
                    throw new InvalidDataException("Broken or cyclic record chain.");
                row.Write(part[4..]);
                next = Int(part, 0);
            }
            var result = row.GetBuffer().AsSpan(0, (int)row.Length);
            result[..4].Clear();
            return result;
        }
    }

    byte[] IndexedRecord(int owner, int pointer, bool point = false, bool forWrite = false)
    {
        // Detach once for a point edit so the read and write use the same
        // private page. Ordinary seeks never pin pages in a transaction.
        var head = forWrite && pages.TryGetValue(pointer >>> 12, out var page)
            ? RecordPart(page, owner, pointer & 4095, true)
            : RecordPart(owner, pointer, true, point);
        if (Int(head, 0) == 0) return head.ToArray();
        return new RecordChain(scan: false).Assemble(this, owner, head).ToArray();
    }
}
