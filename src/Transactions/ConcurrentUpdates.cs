namespace System.Data.SqlServerCe;

internal interface IRowEdit
{
    void Replay(Sdf db);
}

// Keep the encoded before/after pair. Re-evaluating the SET expression at
// commit could produce a different value from the one seen by this session.
internal sealed record PointEdit(string Table, PointLock Key, byte[] Before, byte[]? After) : IRowEdit
{
    public void Replay(Sdf db)
    {
        db.FlushInserts();
        db.Replay(this);
    }
}

internal sealed record SingleInsert(string Table, byte[] Record, IdentityCounter? Next) : IRowEdit
{
    public void Replay(Sdf db)
    {
        var heap = db.Table(Table, true, pointWrite: true);
        Next?.Write(heap.Root!);
        db.SaveInsert(heap, Record);
    }
}

internal sealed record CounterEdit(Dictionary<long, IdentityCounter> Counters) : IRowEdit
{
    public void Replay(Sdf db) => db.RestoreCounters(Counters);
}

internal sealed partial class Sdf
{
    internal sealed record ParentLink(int[] Sources, TableIndex Index, int Primary, string? PrimaryName, string Constraint,
        (IndexCursor Encoder, int[] Ordinals)? EncodedParent, PartialReference? Partial = null);

    internal sealed record PartialReference(string Child, TableIndex Origin, int[] Sources, ParentLink Target);

    // Revisit the protected children once the SET expressions have been
    // evaluated. Stream keys instead of retaining a row per affected child.
    internal void VisitPartialReferences(PartialReference reference, Heap parent, object[] before,
        object[] after, Action<Sdf, ParentLink, Heap, object[], bool> protect)
    {
        var child = Table(reference.Child, false, indexOnly: true);
        var origin = reference.Origin;
        var previous = IndexBytes(origin, parent.Columns, before);
        var values = new object[child.Columns.Length];
        using var reader = new HeapReader(this, child, [], int.MaxValue);
        while (reader.ReadRecord() is { IsEmpty: false } row)
        {
            child.DecodeKeys(row, reference.Sources, values);
            if (HasNullPart(values, reference.Sources) ||
                !IndexBytes(origin, child.Columns, values, reference.Sources).AsSpan().SequenceEqual(previous)) continue;
            child.DecodeKeys(row, reference.Target.Sources, values);
            for (int i = 0; i < reference.Sources.Length; i++)
                values[reference.Sources[i]] = after[origin.Parts[i].Ordinal];
            if (!HasNullPart(values, reference.Target.Sources)) protect(this, reference.Target, child, values, false);
        }
    }

    internal bool ChangedReference(string table, List<IndexLock> changes)
    {
        foreach (var fk in catalog)
        {
            if (Short(fk, 15) != 8 || Int(fk, 61) != 2 || !Same(Name(fk, 7), table)) continue;
            string target = Name(fk, 6);
            foreach (var change in changes)
                if (Same(change.Name, target)) return true;
        }
        return false;
    }

    internal bool CanMergeInsert(string table, out List<ParentLink>? links)
    {
        links = null;
        if (batches.TryGetValue(table, out var batch) && batch.Mergeable)
        {
            links = batch.ParentLinks;
            return true;
        }
        return BindMergeInsert(table, batch, out links);
    }

    bool BindMergeInsert(string table, InsertBatch? batch, out List<ParentLink>? links)
    {
        links = null;
        if (!HasTable(table) || HasTable(ObjectTable)) return false;
        var heap = Table(table, false, indexOnly: true);
        if (!CanMergeRows(table, heap, null, false, out links)) return false;
        var primary = catalog.FirstOrDefault(r => Short(r, 15) == 2 && Short(r, 59) == 1 && Same(Name(r, 0), table));
        if (primary == null || ReadIndex(primary, heap.Columns).Parts is not [var part] ||
            heap.Columns[part.Ordinal].Code is not (CeType.Int or CeType.BigInt)) return false;
        if (batch != null)
        {
            batch.Mergeable = true;
            batch.ParentLinks = links;
        }
        return true;
    }

    // The ordinary point path requires stable parent keys. Cascades use
    // separate locks and replay the full relationship writer.
    internal bool CanMergeRows(string table, Heap heap, WriteTargets? targets, bool delete, out List<ParentLink>? links)
    {
        links = null;
        if (table.StartsWith("__", StringComparison.Ordinal) || heap.RowVersionOrdinal >= 0 ||
            heap.Columns.Any(c => c.Long) || HasTable(TrackingTable) ||
            Triggers(table, delete ? "DELETE" : "UPDATE") != null) return false;
        // Virtual projections use the general statement writer, which
        // does not produce an encoded row edit for transaction replay.
        if ((delete || targets != null) && HasDefinitionTable && ComputedColumns(table).Any()) return false;
        foreach (var fk in catalog)
        {
            if (Short(fk, 15) != 8 || Int(fk, 61) != 2) continue;
            bool child = Same(Name(fk, 0), table);
            string parent = Name(fk, 7);
            bool referenced = Same(parent, table);
            if (!child && !referenced) continue;
            if (delete)
            {
                if (referenced) return false;
                continue;
            }
            if (referenced)
            {
                if (targets == null && !child) return false;
                var target = ReferenceIndex(parent, fk);
                if (targets is { } updated && ReadParts(target, heap.Columns)
                    .Any(p => updated.Contains(heap.Columns[p.Ordinal].Name))) return false;
                if (!child) continue;
            }

            int start = 93 + (Short(fk, 89) & 32767);
            if (start >= fk.Length || (fk.Length - start) % 20 != 0) return false;
            var sources = new int[(fk.Length - start) / 20];
            for (int i = 0; i < sources.Length; i++)
            {
                sources[i] = Int(fk, start + 20 * i) & 4095;
                if (sources[i] >= heap.Columns.Length) return false;
            }
            if (targets is { } assigned && !sources.Any(i => assigned.Contains(heap.Columns[i].Name))) continue;

            var columns = referenced ? heap.Columns : Table(parent, false, indexOnly: true).Columns;
            var index = ReadIndex(ReferenceIndex(parent, fk), columns);
            if (!index.Unique || index.Parts.Length != sources.Length) return false;
            for (int i = 0; i < sources.Length; i++)
            {
                var column = columns[index.Parts[i].Ordinal];
                if (column.WideNumeric || column.Code != heap.Columns[sources[i]].Code) return false;
            }
            int primary = -1;
            (IndexCursor, int[])? encodedParent = null;
            var pk = catalog.FirstOrDefault(r => Short(r, 15) == 2 && Short(r, 59) == 1 && Same(Name(r, 0), parent));
            if (pk != null)
            {
                var parts = ReadParts(pk, columns);
                if (parts is [var part] && columns[part.Ordinal].Code is CeType.Int or CeType.BigInt)
                    primary = part.Ordinal;
                else if (!index.Primary &&
                    parts.All(p => columns[p.Ordinal].Code is CeType.Int or CeType.BigInt or CeType.NVarChar or CeType.UniqueIdentifier))
                    encodedParent = (new IndexCursor(Name(pk, 1), parts, columns, null),
                        Array.ConvertAll(parts, p => p.Ordinal));
            }
            // A self insert can refer to an unflushed row in the same batch.
            if (referenced && targets == null && !index.Primary) return false;
            (links ??= []).Add(new(sources, index, primary, primary < 0 ? null : columns[primary].Name, Name(fk, 1), encodedParent));
        }
        return true;
    }

    byte[] ReferenceIndex(string table, byte[] fk) => catalog.Single(r =>
        Short(r, 15) == 2 && Same(Name(r, 0), table) && Same(Name(r, 1), Name(fk, 6)));

    internal static long ParentLockKey(ParentLink link, Heap child, object[] row) =>
        link.PrimaryName != null ? Convert.ToInt64(row[link.Sources[0]]) :
        EncodedLockId(IndexBytes(link.Index, child.Columns, row, link.Sources));

    // A reference through an alternate index must protect the same primary
    // key as a direct parent update, even after the physical row moves.
    internal long? ParentKey(ParentLink link, Heap child, object[] row, bool inserting)
    {
        var index = link.Index;
        if (index.Primary && link.PrimaryName != null)
        {
            long key = Convert.ToInt64(row[link.Sources[0]]);
            if (inserting && Same(child.Name!, index.Table) && key == Convert.ToInt64(row[link.Primary])) return key;
            if (LockKey(index.Table, new(link.PrimaryName, key), out bool found, out _) == null || !found)
                throw ReferenceError(link.Constraint, false);
            return key;
        }

        var heap = Table(index.Table, false, indexOnly: true);
        var values = Array.ConvertAll(link.Sources, i => row[i]);
        var cursor = new IndexCursor(index.Name, index.Parts, heap.Columns,
            new KeyRange(DbRangeOptions.Match, values, null)) { SingleLookup = true };
        var expected = IndexBytes(index, child.Columns, row, link.Sources);
        // Resolve through the physical index, even if an insert batch
        // cached the parent heap before another transaction moved its key.
        int owner = heap.IndexOwner ?? (Int(heap.Root!, 4) & Mask);
        foreach (var leaf in IndexLeaves(IndexRoot(heap, cursor), range: cursor))
        foreach (var entry in PointEntries(leaf, cursor))
        {
            if (!entry.Key.AsSpan().SequenceEqual(expected)) continue;
            if (index.Primary) return EncodedLockId(expected);
            if (link.Primary < 0 && link.EncodedParent == null) return null;
            var record = heap.ExpandOlderRow(IndexedRecord(owner, entry.Pointer, true));
            if (link.EncodedParent is { } encoded)
            {
                var keys = heap.DecodeKeys(record, encoded.Ordinals);
                try { return EncodedLockId(encoded.Encoder.Key(keys)); }
                catch (NotSupportedException) { return null; } // Unknown sort weights require a table lock.
            }
            return heap.IntegerKey(record, link.Primary);
        }
        throw ReferenceError(link.Constraint, false);
    }

    internal void Replay(PointEdit edit)
    {
        // A peer may have moved the row, even when it only modified a
        // different slot on the same page. Always look up the current pointer.
        var heap = Table(edit.Table, true, indexOnly: true);
        var lookup = edit.Key.Encoded?.Cursor;
        if (lookup == null)
        {
            int ordinal = Array.FindIndex(heap.Columns, c => Same(c.Name, edit.Key.Column));
            object key = heap.Columns[ordinal].Code == CeType.Int ? (object)checked((int)edit.Key.Key) : edit.Key.Key;
            lookup = Lookup(heap, ordinal, new KeyRange(DbRangeOptions.Match, [key], null))
                ?? throw new DBConcurrencyException("Primary index changed during update.");
        }
        var hit = ScanIndex(heap, lookup, bookmarks: edit.After == null).SingleOrDefault();
        if (hit.Values == null || !hit.Record.AsSpan().SequenceEqual(edit.Before))
            throw new DBConcurrencyException("Row changed during update.");
        if (edit.After == null) SaveIndexedDelete(heap, hit.Pointer, hit.Index, hit.Values);
        else SaveIndexedUpdate(heap, hit.Pointer, edit.After, ChangedIndexes(heap, hit.Values, edit.After, false, out _));
    }
}

public sealed partial class SqlCeConnection
{
    readonly List<IRowEdit> edits = [];
    internal bool PointWriter => file?.PointWriter == true;
    internal bool CheckSecondary => file?.CheckSecondary == true;
    internal bool ParentChanged => file is { MovingParent: true } session && database!.Version != session.Shared.Version;

    internal void ProtectParents(Sdf db, Heap heap, byte[] record, object[]? before = null)
    {
        var session = file!;
        if (session.ParentLinks == null) return;
        var after = heap.Decode(record);
        foreach (var link in session.ParentLinks)
        {
            bool changed = before == null;
            foreach (int i in link.Sources)
            {
                if (after[i] is DBNull) { changed = false; break; }
                if (!changed && !after[i].Equals(before![i])) changed = true;
            }
            if (!changed) continue;
            if (link.Partial is { } partial)
                db.VisitPartialReferences(partial, heap, before!, after, ProtectParent);
            else ProtectParent(db, link, heap, after, before == null);
        }
    }

    void ProtectParent(Sdf db, Sdf.ParentLink link, Heap source, object[] values, bool inserting)
    {
        var session = file!;
        // A direct cascade may be creating the requested key.
        // Wait before probing the index, including for a key absent from
        // the old snapshot. NULL references never reach this point.
        if (session.MovingParent && link.Index.Primary)
        {
            session.Shared.Locks.Read(session, link.Index.Table, IsolationLevel.RepeatableRead,
                settings.DefaultLockTimeout, false, false, Sdf.ParentLockKey(link, source, values), true, reference: true);
            var latest = ParentChanged ? Sdf.OpenSession(session.Shared.Version, settings) : db;
            latest.ParentKey(link, source, values, inserting);
            return;
        }
        if (session.MovingParent)
        {
            session.Shared.Locks.WaitForParent(session, link.Index.Table, settings.DefaultLockTimeout);
            if (ParentChanged) db = Sdf.OpenSession(session.Shared.Version, settings);
        }
        long? key = db.ParentKey(link, source, values, inserting);
        session.Shared.Locks.Read(session, link.Index.Table, IsolationLevel.RepeatableRead,
            settings.DefaultLockTimeout, false, false, key, true, reference: true);
    }

    internal bool ProtectCascade(string table, PointLock point, Heap heap, byte[] replacement, List<Sdf.IndexLock> changes)
    {
        var session = file!;
        if (!session.PendingCascade) return false;
        // An unrelated secondary index may change even if the referenced
        // value is byte-identical after conversion to its storage type.
        if (!point.MovesKey && !(pending ?? database!).ChangedReference(table, changes)) return false;
        var version = database!.Version;
        session.Shared.Locks.Write(this, table, false, false, point, replacement: heap.Decode(replacement));
        return version != database.Version;
    }

    internal bool ReserveIndexes(string table, List<Sdf.IndexLock> indexes)
    {
        var session = file!;
        session.Shared.Locks.ReserveIndexes(session, table, indexes, settings.DefaultLockTimeout);
        return database!.Version != session.Shared.Version;
    }

    void RefreshUpdates()
    {
        if (pending == null) { RefreshCommitted(); return; }
        var version = file!.Shared.Version;
        if (!PointWriter || database!.Version == version) return;

        // Recreate savepoint images from the same commit as the live view.
        // Leave the original transaction intact if replay or allocation fails.
        var latest = Sdf.OpenSession(version, settings);
        var next = WritableCopy(latest);
        var points = savepoints.ToArray();
        int applied = 0;
        for (int i = 0; i < points.Length; i++)
        {
            if (points[i].Image == null) continue;
            while (applied < points[i].EditCount) edits[applied++].Replay(next);
            next.FlushInserts();
            if (points[i].Counters.Count != 0) next.RestoreCounters(points[i].Counters);
            points[i] = points[i] with { Image = next };
            next = WritableCopy(next);
        }
        while (applied < edits.Count) edits[applied++].Replay(next);
        next.FlushInserts();
        if (reserved.Count != 0) next.RestoreCounters(reserved);
        CheckSize(next.Length);
        for (int i = 0; i < points.Length; i++) savepoints[i] = points[i];
        database = latest;
        pending = next;
    }
}
