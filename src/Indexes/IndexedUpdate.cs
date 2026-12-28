using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal List<IndexLock> SecondaryLocks(Heap heap, object[] row)
    {
        List<IndexLock> locks = [];
        foreach (var ix in heap.Indexes)
            if (!ix.Primary)
                locks.Add(LeafLock(ix.Name, pages[ix.Page], IndexBytes(ix, heap.Columns, row)));
        return locks;
    }

    internal bool ChangedIndexes(Heap heap, object[] original, byte[] replacement, bool reserve,
        out List<IndexLock>? locks)
    {
        // Compare the stored values after encoding (including rounding and
        // fixed-width padding). An unchanged index key keeps its row pointer.
        object[] stored = heap.Decode(replacement);
        locks = null;
        foreach (var ix in heap.Indexes)
        {
            var before = IndexBytes(ix, heap.Columns, original);
            var after = IndexBytes(ix, heap.Columns, stored);
            if (before.AsSpan().SequenceEqual(after)) continue;
            if (!reserve) return true;
            locks ??= [];
            var root = pages[ix.Page];
            var source = LeafLock(ix.Name, root, before);
            locks.Add(source);
            if (!source.Contains(after)) locks.Add(LeafLock(ix.Name, root, after));
        }
        return locks != null;
    }

    // A rebuild can move or renumber leaves during commit replay. Reserve the
    // logical key interval instead. Equal separators can span both children.
    internal readonly record struct IndexLock(string Name, byte[]? Lower, byte[]? Upper)
    {
        internal bool Contains(byte[] key) =>
            (Lower == null || Lower.AsSpan().SequenceCompareTo(key) < 0) &&
            (Upper == null || Upper.AsSpan().SequenceCompareTo(key) > 0);

        internal bool Overlaps(IndexLock other) => Same(Name, other.Name) &&
            (Lower == null || other.Upper == null || Lower.AsSpan().SequenceCompareTo(other.Upper) < 0) &&
            (Upper == null || other.Lower == null || Upper.AsSpan().SequenceCompareTo(other.Lower) > 0);

        internal IndexLock Union(IndexLock other) => new(Name,
            Lower == null || other.Lower == null ? null : Lower.AsSpan().SequenceCompareTo(other.Lower) < 0 ? Lower : other.Lower,
            Upper == null || other.Upper == null ? null : Upper.AsSpan().SequenceCompareTo(other.Upper) > 0 ? Upper : other.Upper);
    }

    IndexLock LeafLock(string name, byte[] root, byte[] key)
    {
        if (Int(root, 16) >>> 12 == 0) return new(name, null, null);
        return new(name, Boundary(false), Boundary(true));

        byte[]? Boundary(bool upper)
        {
            byte[]? bound = null;
            var page = root;
            Span<byte> separator = stackalloc byte[Size];
            Span<byte> lower = stackalloc byte[Size];
            for (int depth = 0; depth <= 32; depth++)
            {
                int child = Int(page, 16) >>> 12;
                if (child == 0) return bound;
                int count = Int(page, 24) & 4095;
                if (count > 677) throw new InvalidDataException("Invalid index count.");
                int length = 0, lowerLength = -1;
                for (int i = 0; i < count; i++)
                {
                    var (_, start, end, prefix) = IndexSlot(page, i, count, true);
                    length = ExpandIndexKey(page, separator, length, start, end, prefix);
                    int side = separator[..length].SequenceCompareTo(key);
                    if (side > 0 || !upper && side == 0)
                    {
                        if (upper) bound = separator[..length].ToArray();
                        break;
                    }
                    if (!upper)
                    {
                        separator[..length].CopyTo(lower);
                        lowerLength = length;
                    }
                    child = BranchChild(page, i);
                }
                if (lowerLength >= 0) bound = lower[..lowerLength].ToArray();
                if (child < 1029 || !pages.TryGetValue(child, out page!) || Int(page, 4) >> 20 != 6)
                    throw new InvalidDataException("Invalid index child.");
            }
            throw new InvalidDataException("Invalid index depth.");
        }
    }

    internal void SaveIndexedUpdate(Heap heap, int pointer, byte[] replacement, bool keysChanged)
    {
        if (!keysChanged && TryReplaceSlot(heap.Root!, pointer, replacement)) return;

        // A key change or unsupported page split needs the regular
        // writer. Reuse the evaluated row even for non-deterministic SETs.
        var pointers = new List<int>();
        var full = Table(heap.Name!, true, pointers);
        int ordinal = pointers.IndexOf(pointer);
        if (ordinal < 0) throw new InvalidDataException("Index points outside the table.");
        ReplaceRow(full, ordinal, replacement, keysChanged);
        Save(full, updating: true);
    }

    // Sort live slots by physical offset, independent of their logical row
    // order. Validate the free-space accounting before moving any bytes.
    static int LiveSlots(byte[] page, Span<int> order)
    {
        int count = order.Length, used = Int(page, 20) >>> 12;
        if (used > Size - 24 - 4 * count) return -1;
        int live = 0;
        for (int i = 0; i < count; i++)
        {
            int slot = Int(page, Size - 4 * (i + 1));
            if (slot == 1 << 24) continue;
            if (slot >>> 24 is not (0 or 2)) return -1;
            order[live++] = (slot & 4095) << 12 | i;
        }
        order[..live].Sort();
        int end = 0, occupied = 0;
        foreach (int item in order[..live])
        {
            int start = item >> 12;
            int length = (Int(page, Size - 4 * ((item & 4095) + 1)) >>> 12) & 4095;
            if (start < end || length < 4 || start + length > used) return -1;
            occupied += length;
            end = start + length;
        }
        return used - occupied == Int(page, 16) >>> 20 ? live : -1;
    }

    bool TryReplaceSlot(byte[] root, int pointer, byte[] replacement)
    {
        var head = RecordPart(Int(root, 4) & Mask, pointer, true);
        if (ReadInt32LittleEndian(head) == 0)
            return TryWritePart(root, pointer, replacement, true, 0);

        var changes = new List<Action>();
        if (!PlanFragments(root, pointer, replacement, changes)) return false;
        foreach (var change in changes) change();
        return true;
    }

    bool TryWritePart(byte[] root, int pointer, ReadOnlySpan<byte> replacement, bool allowSplit, int continuation)
    {
        var page = pages[pointer >>> 12];
        int index = pointer & 4095;
        int count = SlotCount(page);
        int address = Size - 4 * (index + 1);
        int current = Int(page, address);
        int start = current & 4095;
        int oldLength = (current >>> 12) & 4095;
        Span<int> order = stackalloc int[count];
        int live = LiveSlots(page, order);
        if (live < 0) return false;

        int used = Int(page, 20) >>> 12;
        int limit = Size - 24 - 4 * count;
        int released = Int(page, 16) >>> 20;
        int length = replacement.Length;
        if (length <= oldLength)
        {
            // Leave the unused suffix intact, even for the final slot.
            released += oldLength - length;
        }
        else if (length <= limit - used)
        {
            released += oldLength;
            start = used;
            used += length;
        }
        else
        {
            int available = limit - used + released + oldLength;
            if (length > available)
            {
                if (!allowSplit || !TryAppendFragment(root, pointer, replacement[available..], out continuation))
                    return false;
                length = available;
            }

            // Compact the other records in their original physical order.
            // Slot IDs and any references to these slots remain stable.
            start = 0;
            foreach (int item in order[..live])
            {
                int i = item & 4095;
                if (i == index) continue;
                int offset = Size - 4 * (i + 1);
                int slot = Int(page, offset);
                int bytes = (slot >>> 12) & 4095;
                page.AsSpan(24 + (item >> 12), bytes).CopyTo(page.AsSpan(24 + start));
                WriteInt32LittleEndian(page.AsSpan(offset), (slot & ~4095) | start);
                start += bytes;
            }
            released = 0;
            used = start + length;
        }
        WriteInt32LittleEndian(page.AsSpan(16), (Int(page, 16) & Mask) | released << 20);
        WriteInt32LittleEndian(page.AsSpan(20), used << 12 | count);
        WriteInt32LittleEndian(page.AsSpan(address), (current & (2 << 24)) | length << 12 | start);
        replacement[..length].CopyTo(page.AsSpan(24 + start));
        WriteInt32LittleEndian(page.AsSpan(24 + start), continuation);
        RememberPoint(page);
        AdvancePage(page);
        Store(page);
        // Pages already above the threshold keep their prior directory
        // membership even if they were absent from the free-space list.
        if (length < oldLength && limit - used + released - (oldLength - length) < 64)
            RegisterFreedSpace(root, page);
        if (allowSplit && continuation != 0)
        {
            RememberPoint(root);
            RememberPoint(pages[continuation >>> 12]);
        }
        return true;
    }

    bool TryAppendFragment(byte[] root, int pointer, ReadOnlySpan<byte> remainder, out int continuation)
    {
        continuation = 0;
        int id = Address(root, 39);
        if (id == 0 || id == pointer >>> 12 || !pages.TryGetValue(id, out var tail) ||
            Int(tail, 4) >> 20 != 4 || (Int(tail, 16) & Mask) != (Int(root, 4) & Mask)) return false;
        int count = SlotCount(tail);
        int used = Int(tail, 20) >>> 12;
        int address = Size - 4 * (count + 1);
        int length = remainder.Length + 4;
        if (24 + used + length > address || LiveSlots(tail, stackalloc int[count]) < 0) return false;

        continuation = id << 12 | count;
        WriteInt32LittleEndian(tail.AsSpan(24 + used), 0);
        remainder.CopyTo(tail.AsSpan(28 + used));
        WriteInt32LittleEndian(tail.AsSpan(address), length << 12 | used);
        WriteInt32LittleEndian(tail.AsSpan(20), (used + length) << 12 | (count + 1));
        AdvancePage(tail);
        Store(tail);
        SavePreviousCounts(root);
        AdvancePage(root);
        Store(root);
        return true;
    }
}
