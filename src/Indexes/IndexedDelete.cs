using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal void SaveIndexedDelete(Heap heap, int pointer, int ordinal, object[] values)
    {
        if (TryDeleteSlot(heap, pointer, ordinal, values)) return;

        // A spanning row, page removal or separator change needs the full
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
        if (ReadInt32LittleEndian(head) != 0) return false;
        int released = (Int(page, 16) >>> 20) + head.Length;
        int used = Int(page, 20) >>> 12;
        if (released >= used || used > Size - 24 - 4 * count) return false;

        var changes = new List<Action>();
        foreach (var ix in heap.Indexes)
            if (!PlanIndexDelete(root, ix, pointer, IndexBytes(ix, heap.Columns, values), changes)) return false;

        // CE keeps the payload in free space and marks the slot unused.
        // Only trailing unused slots disappear from the slot count.
        WriteInt32LittleEndian(page.AsSpan(Size - 4 * (index + 1)), 1 << 24);
        while (count > 0 && Int(page, Size - 4 * count) == 1 << 24) count--;
        WriteInt32LittleEndian(page.AsSpan(16), owner | released << 20);
        WriteInt32LittleEndian(page.AsSpan(20), used << 12 | count);
        RememberFreeSpace(root, pointer >>> 12);
        ChangeRowCount(heap, rows - 1);
        AdvancePage(page);
        AdvancePage(root);
        Store(page);
        long revision = ReadInt64LittleEndian(root.AsSpan(8));
        foreach (var change in changes) change();
        RememberPoint(page);
        if (revision == ReadInt64LittleEndian(root.AsSpan(8))) RememberPoint(root);
        Store(root);
        string name = heap.Name!;
        slots = slots.SetItem(name, Bookmarks(name).Without(rows, [ordinal]));
        return true;
    }

    // CE keeps candidate heap pages in ascending logical ID order.
    // Repeated deletes on a listed page leave the directory unchanged.
    static void RememberFreeSpace(byte[] root, int id)
    {
        int count = Int(root, 112);
        if ((uint)count >= 32) return;
        int at = 0;
        while (at < count && Address(root, 39 + at) < id) at++;
        if (at < count && Address(root, 39 + at) == id) return;
        for (int i = count; i > at; i--) SetAddress(root, 39 + i, Address(root, 38 + i));
        SetAddress(root, 39 + at, id);
        WriteInt32LittleEndian(root.AsSpan(112), count + 1);
        AdvancePage(root);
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
            int child = Int(branch, 16) >>> 12, countOffset = 28, i = 0;
            foreach (var entry in IndexEntries(branch, branch: true))
            {
                int order = entry.Key.AsSpan().SequenceCompareTo(key);
                if (order > 0 || order == 0 && (uint)entry.Pointer > (uint)pointer) break;
                // The separator itself would have to move to the next key.
                if (entry.Pointer == pointer) return false;
                int offset = 32 + (Short(branch, Size - 2 * ++i) >> 4);
                child = Int(branch, offset + 8);
                countOffset = offset + 4;
            }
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
        var entries = IndexEntries(leaf).ToList();
        int at = entries.FindIndex(e => e.Pointer == pointer);
        if (at < 0 || !entries[at].Key.AsSpan().SequenceEqual(key) || entries.Count == 1 ||
            at == 0 && Int(leaf, 24) >>> 12 != 0) return false;
        // Preserve the original compression choices unless the successor
        // needs bytes from the deleted key that its new predecessor lacks.
        int count = entries.Count;
        int prefix = at + 1 == count ? 0 : IndexSlot(leaf, at + 1, count, false).Prefix;
        bool shift = prefix == 0 || at > 0 &&
            entries[at - 1].Key.AsSpan().CommonPrefixLength(key) >= prefix;
        if (!ix.Unique)
        {
            if (at + 1 == count && Int(leaf, 20) >>> 12 != 0) return false;
            if ((at == 0 || !entries[at - 1].Key.AsSpan().SequenceEqual(key)) &&
                (at + 1 == count || !entries[at + 1].Key.AsSpan().SequenceEqual(key)))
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
        entries.RemoveAt(at);
        changes.Add(() =>
        {
            if (shift) RemoveIndexSlot(leaf, at, count);
            else PackIndex(leaf, entries, Int(leaf, 24) >>> 12, Int(leaf, 20) >>> 12);
            RememberPoint(leaf);
            AdvancePage(leaf);
            Store(leaf);
        });
        // The modified primary leaf precedes its ancestors on disk.
        if (ix.Primary && depth != 0) changes.Reverse(firstBranch, depth + 1);
        return true;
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
