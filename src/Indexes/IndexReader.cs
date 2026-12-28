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

    internal (int Count, IEnumerable<object[]> Values)? SelectKeys(Heap heap, int ordinal, List<object> values,
        bool heapOrder, Heap.SnapshotProjection? projection)
    {
        int limit = heapOrder ? Math.Max(1024, RowCount(heap) / 4) : int.MaxValue;
        if (values.Count > limit) return null;
        var probes = new List<byte[]>(values.Count);
        IndexCursor? first = null;
        foreach (var value in values)
        {
            if (value is DBNull) continue;
            if (first == null)
            {
                first = Lookup(heap, ordinal, new(DbRangeOptions.Match, [value], null), allowRange: true);
                if (first == null) return null;
                probes.Add(first.MatchKey);
            }
            else
            {
                try { probes.Add(first.MatchKeyFor(value)); }
                catch (Exception ex) when (ex is OverflowException or SqlTypes.SqlTypeException) { return null; }
            }
        }
        if (first == null) return (0, []);
        probes.Sort(static (a, b) => a.AsSpan().SequenceCompareTo(b));
        var reader = new IndexReader(this, heap, first, false, null, probes);
        var matches = reader.MatchKeys(probes, heapOrder, projection);
        return matches.Count > limit ? null : matches;
    }

    // The committed image stays valid when subsequent writes publish a new image.
    // Keep page boundaries and resolve individual keys directly from their slots.
    internal sealed class IndexReader
    {
        readonly Sdf db;
        readonly Heap heap;
        readonly IndexCursor cursor;
        internal string IndexName => cursor.Name;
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
            List<byte[]>? probes = null)
        {
            this.db = db;
            revision = db.Revision;
            this.transaction = transaction;
            this.heap = heap;
            this.cursor = cursor;
            this.single = single;
            leaves = db.IndexLeaves(db.IndexRoot(heap, cursor), range: cursor.ExcludesNulls ? null : cursor, probes: probes);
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
            if (probes == null && cursor.HasBounds)
            {
                start = RangeEdge(end, false);
                end = RangeEdge(end, true);
            }
            next = start;
            origin = cursor.ExcludesNulls ? 0 : start;
            keys = new IndexKeys(cursor.ExcludesNulls ? total : end - start, i => Key(origin + i));
        }

        // Decode a leaf once for statistics, including reverse traversal
        // of a descending index. Each slot contains a length and one fixed-width key.
        internal IndexKeys FixedKeys()
        {
            var column = heap.Columns[cursor.Parts[0].Ordinal];
            int width = column.Bit ? 1 : column.Code == CeType.Numeric ? 18 : column.Size + 1;
            if (width is not (1 or 2 or 3 or 5 or 9 or 17 or 18)) throw new InvalidDataException("Invalid fixed column width.");
            int stride = width + 1;
            byte[] decoded = new byte[677 * stride];
            byte[]? previous = null;
            ReadOnlySpan<byte> At(int ordinal)
            {
                var (page, slot, count) = Locate(ordinal);
                if (page != previous)
                {
                    Span<byte> key = stackalloc byte[width];
                    int length = 0;
                    for (int i = 0; i < count; i++)
                    {
                        var (_, start, end, prefix) = IndexSlot(page, i, count, false);
                        length = ExpandIndexKey(page, key, length, start, end, prefix);
                        byte tag = cursor.Parts[0].Descending ? (byte)~key[0] : key[0];
                        if (length == 0 || length != (tag == 5 ? 1 : width) ||
                            tag is not (5 or 0x45) && !(column.Bit && tag == 0x65))
                            throw new InvalidDataException("Invalid fixed-width key.");
                        decoded[stride * i] = (byte)length;
                        key[..length].CopyTo(decoded.AsSpan(stride * i + 1));
                    }
                    previous = page;
                }
                return decoded.AsSpan(stride * slot + 1, decoded[stride * slot]);
            }
            return new(total, At);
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

        internal delegate void VisitRecord(ReadOnlySpan<byte> record);
        RecordChain? chain;

        // Order-independent aggregates can consume the range directly.
        internal void VisitRange(VisitRecord visit)
        {
            var scan = new ExtentCache.Sequential(sparse: true);
            var seen = new HashSet<int>(RangeCount);
            int current = -1, owner = heap.IndexOwner!.Value;
            ReadOnlyMemory<byte> page = default;
            for (int i = start; i < end; i++)
            {
                int pointer = Pointer(i);
                if (!seen.Add(pointer)) throw new InvalidDataException("Duplicate index pointer.");
                if (current != pointer >>> 12)
                {
                    current = pointer >>> 12;
                    if (!db.pages.ContainsKey(current)) throw new InvalidDataException("Missing record page.");
                    page = db.pages.ReadPage(current, scan);
                }
                var head = RecordPart(page.Span, owner, pointer & 4095, true);
                ReadOnlySpan<byte> row = Int(head, 0) == 0 ? head : (chain ??= new()).Assemble(db, owner, head);
                if (row.Length >= 8 && Int(row, 4) != heap.Columns.Length) row = heap.ExpandOlderRow(row.ToArray());
                visit(row);
            }
        }

        internal (int Count, IEnumerable<object[]> Values) MatchKeys(List<byte[]> probes, bool heapOrder,
            Heap.SnapshotProjection? projection)
        {
            // Merge ordered bounds with compressed slots. Advancing only
            // past smaller probes handles repeated keys on either side.
            Span<byte> key = stackalloc byte[Size];
            var runs = new List<(int Start, int End)>();
            int probe = 0, ordinal = 0, matched = 0, run = -1;
            foreach (var page in leaves)
            {
                int count = Int(page, 24) & 4095, length = 0;
                for (int i = 0; i < count; i++, ordinal++)
                {
                    var (_, offset, limit, prefix) = IndexSlot(page, i, count, false);
                    length = ExpandIndexKey(page, key, length, offset, limit, prefix);
                    while (probe < probes.Count && IndexCursor.Compare(key[..length], probes[probe]) > 0) probe++;
                    if (probe == probes.Count) break;
                    if (IndexCursor.Compare(key[..length], probes[probe]) == 0)
                    {
                        if (run < 0) run = ordinal;
                        matched++;
                    }
                    else if (run >= 0)
                    {
                        runs.Add((run, ordinal));
                        run = -1;
                    }
                }
                if (probe == probes.Count) break;
            }
            if (run >= 0) runs.Add((run, ordinal));
            // IN (SELECT ...) filters the outer scan in heap order, whereas
            // an explicit list of values can return hits in key order.
            return (matched, heapOrder && matched > 1 ? HeapOrder(runs, projection) : ReadRuns());

            IEnumerable<object[]> ReadRuns()
            {
                var scan = new ExtentCache.Sequential(sparse: true);
                int current = -1;
                ReadOnlyMemory<byte> memory = default;
                foreach (var (from, to) in runs)
                for (int i = from; i < to; i++)
                {
                    int pointer = Pointer(i);
                    int page = pointer >>> 12;
                    if (current != page)
                    {
                        memory = db.pages.ReadPage(page, scan);
                        current = page;
                    }
                    if (DecodeRecord(memory.Span, pointer, projection) is { } values) yield return values;
                }
            }
        }

        // A SQL range narrows the candidate set without changing the order
        // of a heap scan (observable with TOP). Do not build all bookmarks.
        internal IEnumerable<object[]> HeapOrder(List<(int Start, int End)>? runs = null,
            Heap.SnapshotProjection? projection = null)
        {
            if (!HasRows) yield break;
            if (runs == null && RangeCount == 1)
            {
                // A single match is already in heap order, wherever its page lies.
                if (DecodeSingle(Pointer(start), projection) is { } values) yield return values;
                yield break;
            }
            if (runs == null && db.heapPagesInIdOrder && RangeCount <= 4096)
            {
                // Unsigned pointers sort by 20-bit page ID, then 12-bit slot.
                // Avoid walking the entire database directory for a small range.
                int length = RangeCount;
                var pointers = System.Buffers.ArrayPool<uint>.Shared.Rent(length);
                try
                {
                    bool ordered = true;
                    for (int i = 0; i < length; i++)
                    {
                        pointers[i] = (uint)Pointer(start + i);
                        if (i > 0 && pointers[i] < pointers[i - 1]) ordered = false;
                    }
                    if (!ordered) Array.Sort(pointers, 0, length);
                    var sparse = new ExtentCache.Sequential(sparse: true);
                    int current = -1;
                    ReadOnlyMemory<byte> data = default;
                    for (int i = 0; i < length; i++)
                    {
                        if (i > 0 && pointers[i] == pointers[i - 1])
                            throw new InvalidDataException("Duplicate index pointer.");
                        int pointer = (int)pointers[i];
                        if (current != pointer >>> 12)
                        {
                            current = pointer >>> 12;
                            if (!db.pages.ContainsKey(current)) throw new InvalidDataException("Missing record page.");
                            data = db.pages.ReadPage(current, sparse);
                        }
                        if (DecodeRecord(data.Span, pointer, projection) is { } values) yield return values;
                    }
                }
                finally
                {
                    System.Buffers.ArrayPool<uint>.Shared.Return(pointers);
                }
                yield break;
            }
            var selected = new Dictionary<int, List<int>>();
            if (runs == null) Collect(start, end);
            else foreach (var run in runs) Collect(run.Start, run.End);

            void Collect(int from, int to)
            {
                for (int i = from; i < to; i++)
                {
                    int pointer = Pointer(i);
                    int page = pointer >>> 12;
                    if (!selected.TryGetValue(page, out var slots)) selected.Add(page, slots = []);
                    slots.Add(pointer & 4095);
                }
            }
            var scan = new ExtentCache.Sequential(sparse: true);
            // A single page is already in heap order. Avoid walking the
            // entire page directory for a short range or list of keys.
            foreach (int page in selected.Count == 1 ? selected.Keys : db.pages.Keys)
            {
                if (!selected.Remove(page, out var slots)) continue;
                if (!db.pages.ContainsKey(page)) throw new InvalidDataException("Missing record page.");
                // Keep one decoded page alive while consuming all matching slots.
                var memory = db.pages.ReadPage(page, scan);
                slots.Sort();
                int previous = -1;
                foreach (int slot in slots)
                {
                    if (previous == slot) throw new InvalidDataException("Duplicate index pointer.");
                    previous = slot;
                    if (DecodeRecord(memory.Span, page << 12 | slot, projection) is { } values) yield return values;
                }
                if (selected.Count == 0) yield break;
            }
            throw new InvalidDataException("Missing record page.");
        }

        object[]? DecodeSingle(int pointer, Heap.SnapshotProjection? projection)
        {
            var page = db.pages.Read(pointer >>> 12, point: true);
            if (page.IsEmpty) throw new InvalidDataException("Missing record page.");
            return DecodeRecord(page, pointer, projection);
        }

        object[]? DecodeRecord(ReadOnlySpan<byte> page, int pointer, Heap.SnapshotProjection? projection)
        {
            int owner = heap.IndexOwner!.Value;
            var head = RecordPart(page, owner, pointer & 4095, true);
            return heap.DecodeRange(Int(head, 0) == 0 ? head : (chain ??= new()).Assemble(db, owner, head), projection);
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
            var values = heap.DecodeStorage(heap.ExpandOlderRow(bytes), deferLong: transaction == null);
            if (transaction != null) anchor = (Key(next).ToArray(), Bookmark(next), false);
            next = single ? end : next + 1;
            return values;
        }
    }
}
