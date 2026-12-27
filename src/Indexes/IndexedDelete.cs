using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal void SaveIndexedDelete(Heap heap, int pointer, int ordinal, object[] values)
    {
        // A parent delete must run referential actions on both initial
        // execution and replay, even when the slot can be removed in place.
        if (!catalog.Any(r => Short(r, 15) == 8 && Int(r, 61) == 2 && Same(Name(r, 7), heap.Name!)) &&
            TryDeleteSlot(heap, pointer, ordinal, values)) return;

        // A page removal or separator change needs the full
        // writer. No pages have been modified while planning the deletion.
        var pointers = new List<int>();
        var full = Table(heap.Name!, true, pointers);
        if ((uint)ordinal >= pointers.Count || pointers[ordinal] != pointer)
            throw new InvalidDataException("Index points outside the table.");
        DeleteRows(full, [ordinal]);
        Save(full, deleting: true);
    }

    bool TryDeleteSlot(Heap heap, int pointer, int ordinal, object[] values)
    {
        var root = heap.Root!;
        int rows = Int(root, 388);
        if (ordinal < 0 || ordinal >= rows) return false;
        int owner = heap.IndexOwner!.Value;
        var page = pages[pointer >>> 12];
        int index = pointer & 4095;
        int count = SlotCount(page);
        var head = RecordPart(owner, pointer, true);
        List<Action>? fragments = null;
        if (ReadInt32LittleEndian(head) != 0)
        {
            fragments = new();
            if (!PlanFragments(root, pointer, null, fragments)) return false;
        }
        int released = (Int(page, 16) >>> 20) + head.Length;
        int used = Int(page, 20) >>> 12;
        if (released >= used || used > Size - 24 - 4 * count) return false;

        var changes = new List<Action>();
        foreach (var ix in heap.Indexes)
            if (!PlanIndexDelete(root, ix, pointer, IndexBytes(ix, heap.Columns, values), changes)) return false;

        ReleaseSlot(page, index, head.Length);
        RememberFreeSpace(root, pointer >>> 12);
        ChangeRowCount(heap, rows - 1);
        AdvancePage(root);
        long revision = ReadInt64LittleEndian(root.AsSpan(8));
        foreach (var change in changes) change();
        RememberPoint(page);
        if (revision == ReadInt64LittleEndian(root.AsSpan(8))) RememberPoint(root);
        if (fragments != null) foreach (var change in fragments) change();
        Store(root);
        string name = heap.Name!;
        slots = slots.SetItem(name, Bookmarks(name).Without(rows, ordinal));
        return true;
    }

    // CE keeps candidate heap pages in ascending logical ID order.
    // Repeated deletes on a listed page leave the directory unchanged.
    static bool RememberFreeSpace(byte[] root, int id)
    {
        int count = Int(root, 112);
        if ((uint)count >= 32) return false;
        int at = 0;
        while (at < count && Address(root, 39 + at) < id) at++;
        if (at < count && Address(root, 39 + at) == id) return false;
        for (int i = count; i > at; i--) SetAddress(root, 39 + i, Address(root, 38 + i));
        SetAddress(root, 39 + at, id);
        WriteInt32LittleEndian(root.AsSpan(112), count + 1);
        AdvancePage(root);
        return true;
    }

    bool PlanIndexDelete(byte[] root, TableIndex ix, int pointer, byte[] key, List<Action> changes)
    {
        int firstBranch = changes.Count;
        var page = pages[ix.Page];
        int depth = 0;
        while (Int(page, 16) >>> 12 != 0)
        {
            if (++depth > 32) throw new InvalidDataException("Invalid index depth.");
            var branch = page;
            int slot = DeleteBranchSlot(branch, key, pointer);
            if (slot < 0) return false;
            int child = slot == 0 ? Int(branch, 16) >>> 12 : BranchChild(branch, slot - 1);
            int countOffset = slot == 0 ? 28 : 36 + (Short(branch, Size - 2 * slot) >> 4);
            if (child < 1029 || !pages.TryGetValue(child, out page) || Int(page, 4) >> 20 != 6 ||
                (Int(page, 16) & 4095) != 0) throw new InvalidDataException("Invalid index child.");
            if (!ix.Primary) continue;
            int subtree = Int(branch, countOffset);
            if (subtree <= 1) return false;
            changes.Add(() =>
            {
                WriteInt32LittleEndian(branch.AsSpan(countOffset), subtree - 1);
                RememberPoint(branch);
                AdvancePage(branch);
                Store(branch);
            });
        }

        var leaf = page;
        int count = Int(leaf, 24) & 4095;
        var (at, shift, duplicate) = DeleteLeafSlot(leaf, count, key, pointer);
        if (at < 0 || count == 1 || at == 0 && Int(leaf, 24) >>> 12 != 0) return false;
        if (!ix.Unique)
        {
            if (at + 1 == count && Int(leaf, 20) >>> 12 != 0) return false;
            if (!duplicate)
            {
                int offset = DistinctOffset(ix);
                if (Int(root, offset) <= 0) return false;
                changes.Add(() =>
                {
                    WriteInt32LittleEndian(root.AsSpan(offset), Int(root, offset) - 1);
                    RememberPoint(root);
                    AdvancePage(root);
                });
            }
        }
        // Only a successor that loses part of its prefix requires repacking.
        var entries = shift ? null : IndexEntries(leaf).ToList();
        entries?.RemoveAt(at);
        changes.Add(() =>
        {
            if (shift) RemoveIndexSlot(leaf, at, count);
            else PackIndex(leaf, System.Runtime.InteropServices.CollectionsMarshal.AsSpan(entries), Int(leaf, 24) >>> 12, Int(leaf, 20) >>> 12);
            RememberPoint(leaf);
            AdvancePage(leaf);
            Store(leaf);
        });
        // The modified primary leaf precedes its ancestors on disk.
        if (ix.Primary && depth != 0) changes.Reverse(firstBranch, depth + 1);
        return true;
    }

    static int DeleteBranchSlot(byte[] branch, ReadOnlySpan<byte> key, int pointer)
    {
        int count = Int(branch, 24) & 4095;
        if (count > 677) throw new InvalidDataException("Invalid index count.");
        Span<byte> current = stackalloc byte[Size];
        int length = 0;
        for (int i = 0; i < count; i++)
        {
            var (candidate, start, end, prefix) = IndexSlot(branch, i, count, true);
            length = ExpandIndexKey(branch, current, length, start, end, prefix);
            int order = current[..length].SequenceCompareTo(key);
            if (order > 0 || order == 0 && (uint)candidate > (uint)pointer) return i;
            // Removing a separator needs the general writer.
            if (candidate == pointer) return -1;
        }
        return count;
    }

    // Reconstruct just one key at a time. Capture predecessor information
    // before replacing its suffix and validate every slot even after a hit.
    static (int At, bool Shift, bool Duplicate) DeleteLeafSlot(byte[] leaf, int count, ReadOnlySpan<byte> key, int pointer)
    {
        if (count > 677) throw new InvalidDataException("Invalid index count.");
        Span<byte> current = stackalloc byte[Size];
        int length = 0, at = -1, shared = 0;
        bool shift = true, duplicate = false, matches = false;
        for (int i = 0; i < count; i++)
        {
            var (candidate, start, end, prefix) = IndexSlot(leaf, i, count, false);
            if (at < 0 && candidate == pointer)
            {
                at = i;
                shared = current[..length].CommonPrefixLength(key);
                duplicate = i > 0 && shared == length && length == key.Length;
            }
            length = ExpandIndexKey(leaf, current, length, start, end, prefix);
            if (i == at) matches = current[..length].SequenceEqual(key);
            if (at >= 0 && i == at + 1)
            {
                shift = prefix <= shared;
                duplicate |= current[..length].SequenceEqual(key);
            }
        }
        return (matches ? at : -1, shift, duplicate);
    }

    static void RemoveIndexSlot(byte[] leaf, int at, int count)
    {
        int Slot(int i) => Short(leaf, Size - 2 * (i + 1));
        int start = 32 + (Slot(at) >> 4);
        int end = 32 + (Slot(at + 1) >> 4);
        int limit = 32 + (Slot(count) >> 4);
        leaf.AsSpan(end, limit - end).CopyTo(leaf.AsSpan(start));
        for (int i = at; i < count; i++)
        {
            int slot = Slot(i + 1) - ((end - start) << 4);
            WriteUInt16LittleEndian(leaf.AsSpan(Size - 2 * (i + 1)), (ushort)slot);
        }
        WriteInt32LittleEndian(leaf.AsSpan(24), Int(leaf, 24) - 1);
    }
}
