namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    byte[] IndexRoot(Heap heap, IndexCursor cursor)
    {
        var descriptor = catalog.SingleOrDefault(r => Short(r, 15) == 2 && Same(Name(r, 0), heap.Name!) &&
            Same(Name(r, 1), cursor.Name)) ?? throw new DBConcurrencyException("Index no longer exists.");
        return pages[Int(descriptor, 55)];
    }

    internal IndexReader? SelectRange(Heap heap, IndexCursor cursor)
    {
        var reader = new IndexReader(this, heap, cursor, false, null);
        // Prefer a sequential scan to sorting a large fraction of the table.
        return reader.RangeCount > Math.Max(1024, RowCount(heap) / 4) ? null : reader;
    }

    internal (int Count, IEnumerable<object[]> Values)? SelectKeys(Heap heap, int ordinal, List<object> values)
    {
        // Keep the scan for long lists. Deduplicate after encoding so
        // different literal forms of the same key share a probe.
        if (values.Count > 64) return null;
        var seen = new HashSet<byte[]>(KeyBytes.Instance);
        var matches = new List<(byte[] Key, IndexReader Reader)>();
        IndexCursor? first = null;
        byte[]? root = null;
        int count = 0;
        foreach (var value in values)
        {
            if (value is DBNull) continue;
            var range = new KeyRange(DbRangeOptions.Match, [value], null);
            IndexCursor cursor;
            if (first == null)
            {
                first = Lookup(heap, ordinal, range, allowRange: true);
                if (first == null) return null;
                root = IndexRoot(heap, first);
                cursor = first;
            }
            else
            {
                try { cursor = new(first.Name, first.Parts, heap.Columns, range); }
                catch (Exception ex) when (ex is OverflowException or SqlTypes.SqlTypeException) { return null; }
            }
            if (!seen.Add(cursor.MatchKey)) continue;
            var reader = new IndexReader(this, heap, cursor, false, null, root);
            if (!reader.HasRows) continue;
            count = checked(count + reader.RangeCount);
            matches.Add((cursor.MatchKey, reader));
        }
        // CE visits disjoint matches in physical index order, including
        // descending components and all trailing columns of a composite key.
        matches.Sort(static (a, b) => a.Key.AsSpan().SequenceCompareTo(b.Key));
        return (count, matches.SelectMany(match => match.Reader.IndexOrder()));
    }

    // The committed image stays valid when subsequent writes publish a new image.
    // Keep page boundaries and resolve individual keys directly from their slots.
    internal sealed class IndexReader
    {
        readonly Sdf db;
        readonly Heap heap;
        readonly IndexCursor cursor;
        readonly bool single;
        readonly List<byte[]> leaves;
        readonly int[] ends;
        readonly int start, end, total;
        readonly int origin;
        readonly IndexKeys keys;
        int next, cached = -1;
        bool missingSeek;
        internal bool Deleted { get; private set; }
        readonly SqlCeTransaction? transaction;
        readonly object revision;
        Dictionary<int, PageStart>? starts;
        (byte[] Key, long Id, bool Pending)? anchor;
        internal object Gate => transaction?.ActiveSession?.TransactionGate ?? this;

        internal IndexReader(Sdf db, Heap heap, IndexCursor cursor, bool single, SqlCeTransaction? transaction,
            byte[]? root = null)
        {
            this.db = db;
            revision = db.Revision;
            this.transaction = transaction;
            this.heap = heap;
            this.cursor = cursor;
            this.single = single;
            leaves = db.IndexLeaves(root ?? db.IndexRoot(heap, cursor), range: cursor.ExcludesNulls ? null : cursor);
            leaves.RemoveAll(p => (Int(p, 24) & 4095) == 0);
            ends = new int[leaves.Count];
            for (int i = 0; i < leaves.Count; i++)
            {
                int count = Int(leaves[i], 24) & 4095;
                if (count > 677) throw new InvalidDataException("Invalid index count.");
                end = checked(end + count);
                ends[i] = end;
            }
            total = end;
            if (cursor.HasBounds)
            {
                start = RangeEdge(end, false);
                end = RangeEdge(end, true);
            }
            next = start;
            origin = cursor.ExcludesNulls ? 0 : start;
            keys = new IndexKeys(cursor.ExcludesNulls ? total : end - start, i => Key(origin + i));
        }

        int RangeEdge(int count, bool upper)
        {
            int lo = 0, hi = count;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                int side = cursor.RangePosition(Key(mid));
                if (side < 0 || upper && side == 0) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }

        (byte[] Page, int Slot, int Count) Locate(int ordinal)
        {
            if (cached < 0 || ordinal >= ends[cached] || cached > 0 && ordinal < ends[cached - 1])
            {
                int leaf = Array.BinarySearch(ends, ordinal + 1);
                cached = leaf < 0 ? ~leaf : leaf;
            }
            int first = cached == 0 ? 0 : ends[cached - 1];
            return (leaves[cached], ordinal - first, ends[cached] - first);
        }

        // A compressed slot inherits a prefix from its predecessor. Walk
        // backwards until all bytes needed for this particular key are known.
        byte[] scratch = [];
        ReadOnlySpan<byte> Key(int ordinal)
        {
            var (page, slot, count) = Locate(ordinal);
            int size = 0;
            int missing = 0;
            for (int i = slot; i >= 0; i--)
            {
                var (_, offset, limit, prefix) = IndexSlot(page, i, count, false);
                int length = prefix + limit - offset;
                if (length > Size || length < missing) throw new InvalidDataException("Invalid index prefix.");
                if (i == slot)
                {
                    if (prefix == 0) return page.AsSpan(offset, length);
                    if (scratch.Length < length) scratch = new byte[Math.Max(512, length)];
                    size = length;
                    missing = length;
                }
                if (prefix < missing)
                {
                    page.AsSpan(offset, missing - prefix).CopyTo(scratch.AsSpan(prefix));
                    missing = prefix;
                }
                if (missing == 0) return scratch.AsSpan(0, size);
            }
            throw new InvalidDataException("Missing index prefix.");
        }

        int Pointer(int ordinal)
        {
            var (page, slot, count) = Locate(ordinal);
            return IndexSlot(page, slot, count, false).Pointer;
        }

        long Bookmark(int ordinal)
        {
            starts ??= db.PageOrdinals(heap.IndexOwner!.Value);
            return db.Bookmarks(heap.Name!).Id(db.RecordOrdinal(starts, Pointer(ordinal)));
        }

        // A transaction can stage inserts on the same Sdf instance, so compare
        // revisions rather than instance identity. Do not retain old row data.
        internal IndexReader Refresh(bool seeking)
        {
            if (transaction == null) return this;
            transaction.EnsureActive();
            var current = transaction.ActiveSession!.Snapshot(transaction, false);
            if (revision == current.Revision) return this;
            current.FlushInserts();
            var fresh = current.Table(heap.Name!, false, indexOnly: true);
            if (!heap.Columns.SequenceEqual(fresh.Columns) ||
                db.Bookmarks(heap.Name!).Generation != current.Bookmarks(heap.Name!).Generation)
                throw new DBConcurrencyException("Indexed table changed.");
            var updated = new IndexReader(current, fresh, cursor, single, transaction);
            if (anchor is not { } saved) return updated;
            updated.anchor = saved;
            if (single && !saved.Pending) updated.next = updated.end;
            else if (saved.Pending)
            {
                while (updated.next < updated.end && updated.Bookmark(updated.next) != saved.Id) updated.next++;
                if (!seeking && updated.next == updated.end)
                {
                    updated.missingSeek = true;
                    updated.anchor = (saved.Key, saved.Id, false);
                    updated.Resume(saved.Key, saved.Id);
                }
            }
            else updated.Resume(saved.Key, saved.Id);
            return updated;
        }

        void Resume(byte[] key, long id)
        {
            int lo = start, hi = end;
            while (lo < hi)
            {
                int mid = lo + (hi - lo) / 2;
                int cmp = Key(mid).SequenceCompareTo(key);
                if (cmp < 0 || cmp == 0 && Bookmark(mid) < id) lo = mid + 1;
                else hi = mid;
            }
            next = lo;
            if (lo < end && Bookmark(lo) == id) next++;
        }

        internal int RangeCount => Math.Max(0, end - start);

        internal IEnumerable<object[]> IndexOrder()
        {
            for (int i = start; i < end; i++) yield return DecodeSingle(Pointer(i));
        }

        // A SQL range narrows the candidate set without changing the order
        // of a heap scan (observable with TOP). Do not build all bookmarks.
        internal IEnumerable<object[]> HeapOrder()
        {
            if (!HasRows) yield break;
            if (RangeCount == 1)
            {
                // A single match is already in heap order, wherever its page lies.
                yield return DecodeSingle(Pointer(start));
                yield break;
            }
            var selected = new Dictionary<int, List<int>>();
            for (int i = start; i < end; i++)
            {
                int pointer = Pointer(i);
                int page = pointer >>> 12;
                if (!selected.TryGetValue(page, out var slots)) selected.Add(page, slots = []);
                slots.Add(pointer & 4095);
            }
            var scan = new ExtentCache.Sequential(sparse: true);
            foreach (int page in db.pages.Keys)
            {
                if (!selected.Remove(page, out var slots)) continue;
                // Keep one decoded page alive while consuming all matching slots.
                var memory = db.pages.ReadPage(page, scan);
                slots.Sort();
                int previous = -1;
                foreach (int slot in slots)
                {
                    if (previous == slot) throw new InvalidDataException("Duplicate index pointer.");
                    previous = slot;
                    yield return DecodeRecord(memory.Span, page << 12 | slot);
                }
                if (selected.Count == 0) yield break;
            }
            throw new InvalidDataException("Missing record page.");
        }

        object[] DecodeSingle(int pointer)
        {
            var page = db.pages.Read(pointer >>> 12, point: true);
            if (page.IsEmpty) throw new InvalidDataException("Missing record page.");
            return DecodeRecord(page, pointer);
        }

        object[] DecodeRecord(ReadOnlySpan<byte> page, int pointer)
        {
            int owner = heap.IndexOwner!.Value;
            var head = RecordPart(page, owner, pointer & 4095, true);
            return heap.DecodeRange(Int(head, 0) == 0 ? head : db.IndexedRecord(owner, pointer));
        }

        internal bool HasRows => start < end;

        internal void Rewind()
        {
            next = start;
            anchor = null;
            Deleted = missingSeek = false;
        }

        internal bool Seek(DbSeekOptions mode, object[] values)
        {
            int found = origin + cursor.Find(keys, mode, values);
            if (found < (cursor.CanSeekBeforeStart ? 0 : start) || found >= end) return false;
            if (transaction != null) anchor = (Key(found).ToArray(), Bookmark(found), true);
            Deleted = false;
            next = found;
            return true;
        }

        internal object[]? Read()
        {
            Deleted = missingSeek;
            if (missingSeek)
            {
                missingSeek = false;
                if (single) next = end;
                return null;
            }
            if (next >= end) return null;
            int pointer = Pointer(next);
            var bytes = db.IndexedRecord(heap.IndexOwner!.Value, pointer);
            var values = heap.DecodeStorage(heap.ExpandOlderRow(bytes));
            if (transaction != null) anchor = (Key(next).ToArray(), Bookmark(next), false);
            next = single ? end : next + 1;
            return values;
        }
    }
}
