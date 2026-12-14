using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // This hint belongs only to the exact committed snapshot that packed the
    // table. Reopening, refreshing or publishing a different write drops it.
    internal string? PackedTable { get; private set; }

    bool CanWriteLocally(string name, Column[] columns) =>
        !columns.Any(c => c.Long) && !HasTable(TrackingTable) &&
        !catalog.Any(r => Short(r, 15) == 8 && Int(r, 61) == 2 &&
            (Same(Name(r, 0), name) || Same(Name(r, 7), name)));

    internal void RememberInsert(Heap heap)
    {
        if (CanWriteLocally(heap.Name!, heap.Columns)) PackedTable = heap.Name;
    }

    internal int SaveInsert(Heap heap, byte[] row)
    {
        if (heap.IndexOwner != null)
        {
            int ordinal = Int(heap.Root!, 388);
            if (TryAppend(heap, row)) return ordinal;
            // No pages were modified. Reuse the private root, including any
            // identity already reserved by this statement.
            heap = Table(heap.Name!, true);
        }
        heap.Rows.Add(row);
        Save(heap);
        return heap.Rows.Count - 1;
    }

    bool TryAppend(Heap heap, byte[] row)
    {
        var root = heap.Root!;
        int id = Address(root, 39);
        if (id == 0 || !pages.TryGetValue(id, out var tail) || Int(tail, 4) >> 20 != 4 ||
            (Int(tail, 16) & Mask) != heap.IndexOwner) return false;
        int slots = Int(tail, 20) & 4095, used = Int(tail, 20) >>> 12;
        int slot = Size - 4 * (slots + 1);
        // A repack after deletion may leave spare empty pages at the end.
        // Let the regular packer fill the earliest available page first.
        if (slots == 0 || 24 + used + row.Length > slot) return false;

        // Only a new last key leaves all separators and existing pointers
        // unchanged. Plan all indexes before writing any page.
        var updates = new List<Action>();
        var values = heap.Decode(row);
        foreach (var index in heap.Indexes)
        {
            var key = IndexBytes(index, heap.Columns, values);
            var page = pages[index.Page];
            while (Int(page, 16) >>> 12 != 0)
            {
                int count = Int(page, 24) & 4095;
                if (count == 0) return false;
                var parent = page;
                int offset = 32 + (Short(parent, Size - 2 * count) >> 4);
                page = pages[Int(parent, offset + 8)];
                updates.Add(() =>
                {
                    WriteInt32LittleEndian(parent.AsSpan(offset + 4), checked(Int(parent, offset + 4) + 1));
                    Store(parent);
                });
            }

            var leaf = page;
            var entries = IndexEntries(leaf).ToList();
            if (entries.Count == 0 || entries[^1].Key.AsSpan().SequenceCompareTo(key) >= 0) return false;
            int prefix = SharedPrefix(entries[^1].Key, key);
            int end = 32 + (Short(leaf, Size - 2 * (entries.Count + 1)) >> 4);
            if (end + 4 + PrefixSize(prefix) + key.Length - prefix > Size - 2 * (entries.Count + 2))
                return false;
            entries.Add((id << 12 | slots, key));
            updates.Add(() =>
            {
                PackIndex(leaf, entries, Int(leaf, 24) >>> 12, 0);
                Store(leaf);
            });
        }

        row.CopyTo(tail, 24 + used);
        WriteInt32LittleEndian(tail.AsSpan(slot), 2 << 24 | row.Length << 12 | used);
        WriteInt32LittleEndian(tail.AsSpan(20), (used + row.Length) << 12 | (slots + 1));
        ChangeRowCount(heap, checked(Int(root, 388) + 1));
        foreach (var index in heap.Indexes)
        {
            if (index.Unique) continue;
            int offset = DistinctOffset(index);
            WriteInt32LittleEndian(root.AsSpan(offset), checked(Int(root, offset) + 1));
        }
        Store(tail);
        Store(root);
        foreach (var apply in updates) apply();
        return true;
    }
}
