using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    bool CanWriteLocally(string name, Column[] columns) =>
        !columns.Any(c => c.Long) && !HasTable(TrackingTable) &&
        !catalog.Any(r => Short(r, 15) == 8 && Int(r, 61) == 2 &&
            (Same(Name(r, 0), name) || Same(Name(r, 7), name)));

    internal int SaveInsert(Heap heap, byte[] row)
    {
        if (heap.IndexOwner != null)
        {
            int ordinal = Int(heap.Root!, 388);
            if (TryAppend(heap, [row])) return ordinal;
            // No pages were modified. Reuse the private root, including any
            // identity already reserved by this statement.
            heap = Table(heap.Name!, true);
        }
        heap.Rows.Add(row);
        Save(heap);
        return heap.Rows.Count - 1;
    }

    bool TryAppend(Heap heap, ReadOnlySpan<byte[]> rows)
    {
        var root = heap.Root!;
        int owner = Int(root, 4) & Mask;
        int id = Address(root, 39);
        int lastId = pages.LeafIds(owner).LastOrDefault();
        if (lastId == 0) return false;
        if (id == 0 && Int(root, 112) == 0 && Int(root, 16) != 0) id = lastId;
        if (id == 0 || !pages.TryGetValue(id, out var tail) || Int(tail, 4) >> 20 != 4 ||
            (Int(tail, 16) & Mask) != owner) return false;
        int slots = SlotCount(tail), used = Int(tail, 20) >>> 12;
        int available = Size - 24 - used - 4 * slots;
        if (slots == 0 || rows.Length == 0 || rows.Length > (Size - 24) / 8) return false;
        foreach (var row in rows) available -= row.Length + 4;

        // A table reopened from disk may have gaps, a chain or a tail that
        // is not the final page in scan order. Keep the bookmark ordinal valid.
        if (lastId != id ||
            LiveSlots(tail, stackalloc int[slots]) != slots) return false;

        Action? extend = null;
        if (available < 0 || Address(root, 39) == 0)
        {
            if (rows.Length != 1 || rows[0].Length > Size - 28) return false;
            extend = PlanNewTail(root, owner, id, out var next);
            if (extend == null) return false;
            tail = next;
            id = Int(tail, 4) & Mask;
            slots = used = 0;
        }

        // Plan every index in private buffers. A statement that needs the
        // full writer must still see the original table and allocation maps.
        var updates = new List<Action>();
        int distinct = 0;
        PointReservations? reservations = null;
        int priorChanges = 0;
        foreach (var index in heap.Indexes)
        {
            var page = pages[index.Page];
            int depth = 0;
            while (Int(page, 16) >>> 12 != 0)
            {
                if (++depth > 32) throw new InvalidDataException("Invalid index depth.");
                int count = Int(page, 24) & 4095;
                if (count == 0) return false;
                var parent = page;
                int offset = 32 + (Short(parent, Size - 2 * count) >> 4);
                int added = rows.Length;
                int child = Int(parent, offset + 8);
                if (rows.Length == 1 && index.Primary)
                {
                    var incoming = IndexBytes(index, heap.Columns, heap.Decode(rows[0]));
                    int separator = 0;
                    child = Int(parent, 16) >>> 12;
                    offset = 24;
                    foreach (var entry in IndexEntries(parent, branch: true))
                    {
                        if (entry.Key.AsSpan().SequenceCompareTo(incoming) > 0) break;
                        offset = 32 + (Short(parent, Size - 2 * ++separator) >> 4);
                        child = Int(parent, offset + 8);
                    }
                }
                if (child < 1029 || !pages.TryGetValue(child, out page) ||
                    Int(page, 4) >> 20 != 6 || (Int(page, 16) & 4095) != 0)
                    throw new InvalidDataException("Invalid index child.");
                // CE maintains exact subtree counts only on the primary index.
                if (!index.Primary) continue;
                updates.Add(() =>
                {
                    WriteInt32LittleEndian(parent.AsSpan(offset + 4), checked(Int(parent, offset + 4) + added));
                    AdvancePage(parent, added);
                    RememberPoint(parent);
                    Store(parent);
                });
            }

            var leaf = page;
            int entryCount = Int(leaf, 24) & 4095;
            bool lastLeaf = Int(leaf, 20) >>> 12 == 0;
            if (entryCount == 0 || !lastLeaf && (rows.Length != 1 || !index.Primary)) return false;
            // Increasing keys only need the previous upper bound. Decode
            // the planned leaf if the batch starts inserting between keys.
            List<(int Pointer, byte[] Key)>? entries = null;
            byte[]? lastKey = null;
            var planned = (byte[])leaf.Clone();
            int newKeys = 0;
            Action? publishSplit = null;
            for (int i = 0; i < rows.Length; i++)
            {
                var key = IndexBytes(index, heap.Columns, heap.Decode(rows[i]));
                int pointer = id << 12 | (slots + i);
                int at;
                bool duplicate;
                int count = entryCount + i;
                if (i == 0)
                    (at, duplicate) = FindInsertion(leaf, entryCount, pointer, key);
                else if (lastKey != null && lastKey.AsSpan().SequenceCompareTo(key) < 0)
                    (at, duplicate) = (count, false);
                else
                {
                    entries ??= IndexEntries(planned).ToList();
                    at = entries.Count;
                    while (at > 0)
                    {
                        var previous = entries[at - 1];
                        int order = previous.Key.AsSpan().SequenceCompareTo(key);
                        if (order < 0 || order == 0 && (uint)previous.Pointer < (uint)pointer) break;
                        at--;
                    }
                    duplicate = at > 0 && entries[at - 1].Key.AsSpan().SequenceEqual(key) ||
                        at < entries.Count && entries[at].Key.AsSpan().SequenceEqual(key);
                }
                if (at == 0 && Int(leaf, 24) >>> 12 != 0) return false;
                if (duplicate && index.Unique) throw SqlCeException.Duplicate(index.Table, index.Name);
                if (!TryInsertIndexSlot(planned, at, count, pointer, key))
                {
                    if (!CompressLeaf(planned, count)) return false;
                    if (!TryInsertIndexSlot(planned, at, count, pointer, key))
                    {
                        if (!lastLeaf || rows.Length != 1 || extend != null || depth > 1)
                            return false;
                        publishSplit = PlanLeafSplit(reservations ??= new(this), priorChanges, index.Primary,
                            pages[index.Page], leaf, planned, count, at, pointer, key);
                        if (publishSplit == null) return false;
                        // The split replaces the parent's ordinary count increment.
                        if (depth != 0 && index.Primary) updates.RemoveAt(updates.Count - 1);
                    }
                }
                lastKey = entries == null && at == count ? key : null;
                entries?.Insert(at, (pointer, key));
                if (!duplicate && !index.Unique) newKeys++;
            }
            distinct += newKeys;
            if (newKeys != 0)
            {
                int offset = DistinctOffset(index);
                updates.Add(() => WriteInt32LittleEndian(root.AsSpan(offset), checked(Int(root, offset) + newKeys)));
            }
            if (publishSplit != null)
            {
                updates.Add(publishSplit);
                priorChanges += depth == 0 ? 4 : 5;
                continue;
            }
            priorChanges += index.Primary ? depth + 1 : 1;
            AdvancePage(planned, rows.Length);
            updates.Add(() =>
            {
                planned.CopyTo(leaf, 0);
                RememberPoint(leaf);
                Store(leaf);
            });
            if (index.Primary && depth != 0) updates.Reverse(updates.Count - depth - 1, depth + 1);
        }

        foreach (var row in rows)
        {
            row.CopyTo(tail, 24 + used);
            WriteInt32LittleEndian(tail.AsSpan(Size - 4 * ++slots), 2 << 24 | row.Length << 12 | used);
            used += row.Length;
        }
        WriteInt32LittleEndian(tail.AsSpan(20), used << 12 | slots);
        ChangeRowCount(heap, checked(Int(root, 388) + rows.Length));
        AdvancePage(root, 2 * rows.Length + distinct);
        AdvancePage(tail, rows.Length);
        RememberPoint(root);
        extend?.Invoke();
        RememberPoint(tail);
        Store(tail);
        foreach (var apply in updates) apply();
        Store(root);
        return true;
    }

    // Reserve a new logical ID only after all index changes have been planned.
    // The temporary address must also be valid if a later statement in this
    // transaction reads the page or switches back to the full writer.
    Action? PlanNewTail(byte[] root, int owner, int last, out byte[] tail)
    {
        tail = [];
        if (Int(root, 112) is < 0 or > 1) return null;
        var maps = DirectoryBitmap(root, pages.LeafIds(owner));
        int leafCount = Int(root, 16);
        if (maps == null && leafCount >= 32) return null;
        var allocate = ReservePointPage(new(this), 4, owner, out tail);
        if (allocate == null) return null;
        int id = Int(tail, 4) & Mask;
        byte[]? bitmap = null;
        if (id <= last || maps != null && !maps.TryGetValue(id / BitmapBits, out bitmap)) return null;
        int bit = id % BitmapBits;
        return () =>
        {
            allocate();
            if (bitmap == null) InsertHeapAddress(root, leafCount, id);
            else
            {
                WriteUInt16LittleEndian(bitmap.AsSpan(16), checked((ushort)(Short(bitmap, 16) + 1)));
                WriteUInt16LittleEndian(bitmap.AsSpan(20), (ushort)bit);
                bitmap[32 + bit / 8] |= (byte)(1 << (bit % 8));
                AdvancePage(bitmap);
                RememberPoint(bitmap);
                Store(bitmap);
            }
            WriteInt32LittleEndian(root.AsSpan(16), leafCount + 1);
            WriteInt32LittleEndian(root.AsSpan(112), 1);
            SetAddress(root, 39, id);
        };
    }

    static (int Position, bool Duplicate) FindInsertion(byte[] leaf, int count, int pointer, ReadOnlySpan<byte> key)
    {
        if (count > 677) throw new InvalidDataException("Invalid index count.");
        // Retain the previous prefix in the same buffer. Check every slot,
        // including successors that do not participate in the comparison.
        Span<byte> current = stackalloc byte[Size];
        int length = 0, at = count;
        bool duplicate = false;
        for (int i = 0; i < count; i++)
        {
            var (candidate, start, end, prefix) = IndexSlot(leaf, i, count, false);
            if (prefix > length || prefix + end - start > Size)
                throw new InvalidDataException("Invalid index prefix.");
            length = prefix + end - start;
            if (at != count) continue;
            leaf.AsSpan(start, end - start).CopyTo(current[prefix..]);
            int order = current[..length].SequenceCompareTo(key);
            if (order == 0) duplicate = true;
            if (order > 0 || order == 0 && (uint)candidate >= (uint)pointer) at = i;
        }
        return (at, duplicate);
    }

    // Before splitting a full leaf CE compresses the existing slots in
    // place, then appends the incoming key without prefix compression.
    static bool CompressLeaf(byte[] leaf, int count)
    {
        Span<byte> previous = stackalloc byte[Size];
        int target = 32, previousLength = 0;
        for (int i = 0; i < count; i++)
        {
            var (_, start, end, oldPrefix) = IndexSlot(leaf, i, count, false);
            int slot = Size - 2 * (i + 1);
            int source = 32 + (Short(leaf, slot) >> 4);
            var suffix = leaf.AsSpan(start, end - start);
            if (oldPrefix > previousLength || oldPrefix + suffix.Length > Size)
                throw new InvalidDataException("Invalid index prefix.");
            int prefix = oldPrefix;
            if (oldPrefix == 0 && i % 32 != 0)
                prefix = SharedPrefix(previous[..previousLength], suffix);
            if (prefix >= 128 || (Short(leaf, slot) & 14) != 0) return false;
            suffix.CopyTo(previous[oldPrefix..]);
            previousLength = oldPrefix + suffix.Length;
            int length = 4 + PrefixSize(prefix) + previousLength - prefix;
            if (source + length > end) return false;
            if (prefix != 0 && oldPrefix == 0)
            {
                leaf[source + 4] = (byte)prefix;
                previous[prefix..previousLength].CopyTo(leaf.AsSpan(source + 5));
            }
            leaf.AsSpan(source, length).CopyTo(leaf.AsSpan(target));
            WriteUInt16LittleEndian(leaf.AsSpan(slot), (ushort)(((target - 32) << 4) | (prefix == 0 ? 0 : 1)));
            target += length;
        }
        WriteUInt16LittleEndian(leaf.AsSpan(Size - 2 * (count + 1)), (ushort)((target - 32) << 4));
        AdvancePage(leaf);
        return true;
    }

    static bool TryInsertIndexSlot(byte[] leaf, int at, int count, int pointer, byte[] key)
    {
        int Slot(int i) => Short(leaf, Size - 2 * (i + 1));
        int start = 32 + (Slot(at) >> 4);
        int end = 32 + (Slot(count) >> 4);
        int length = 4 + key.Length;
        if (end + length > Size - 2 * (count + 2)) return false;
        // In sorted order an intervening key shares the prefix common to its
        // neighbors. Check it before retaining the encoded successor.
        if (at < count)
        {
            int prefix = IndexSlot(leaf, at, count, false).Prefix;
            if (prefix != 0 && (at == 0 || prefix > key.Length ||
                !IndexEntries(leaf).ElementAt(at).Key.AsSpan(0, prefix).SequenceEqual(key.AsSpan(0, prefix))))
                return false;
        }
        leaf.AsSpan(start, end - start).CopyTo(leaf.AsSpan(start + length));
        for (int i = count; i >= at; i--)
            WriteUInt16LittleEndian(leaf.AsSpan(Size - 2 * (i + 2)), (ushort)(Slot(i) + (length << 4)));
        WriteUInt16LittleEndian(leaf.AsSpan(Size - 2 * (at + 1)), (ushort)((start - 32) << 4));
        WriteInt32LittleEndian(leaf.AsSpan(start), pointer);
        key.CopyTo(leaf, start + 4);
        WriteInt32LittleEndian(leaf.AsSpan(24), Int(leaf, 24) + 1);
        return true;
    }
}
