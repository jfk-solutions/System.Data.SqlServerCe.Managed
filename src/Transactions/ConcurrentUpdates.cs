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
    internal sealed record ParentLink(int Source, string Parent, string Key, string Constraint);

    internal bool CanMergeInsert(string table, out List<ParentLink>? links)
    {
        links = null;
        if (batches.TryGetValue(table, out var batch) && batch.Mergeable)
        {
            links = batch.ParentLinks;
            return true;
        }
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

    // Only allow overlapping changes when the set of parent keys is stable.
    // Key changes and cascades still go through the full relationship writer.
    internal bool CanMergeRows(string table, Heap heap, string? assignment, bool delete, out List<ParentLink>? links)
    {
        links = null;
        if (table.StartsWith("__", StringComparison.Ordinal) || heap.RowVersionOrdinal >= 0 ||
            heap.Columns.Any(c => c.Long) || HasTable(TrackingTable)) return false;
        foreach (var fk in catalog)
        {
            if (Short(fk, 15) != 8 || Int(fk, 61) != 2) continue;
            bool child = Same(Name(fk, 0), table);
            string parent = Name(fk, 7);
            bool referenced = Same(parent, table);
            if (!child && !referenced) continue;
            if (delete || child && referenced) return false;
            if (referenced)
            {
                if (assignment == null) return false;
                var target = ReferenceIndex(parent, fk);
                if (ReadParts(target, heap.Columns).Any(p => Same(heap.Columns[p.Ordinal].Name, assignment)))
                    return false;
                continue;
            }
            int start = 93 + (Short(fk, 89) & 32767);
            if (start + 20 != fk.Length) return false;
            int source = Int(fk, start) & 4095;
            if (source >= heap.Columns.Length) return false;
            var column = heap.Columns[source];
            if (assignment != null && !Same(assignment, column.Name)) continue;
            var index = ReferenceIndex(parent, fk);
            if (Short(index, 59) != 1 || column.Code is not (CeType.Int or CeType.BigInt)) return false;
            var columns = Table(parent, false, indexOnly: true).Columns;
            if (ReadParts(index, columns) is not [var part] || column.Code != columns[part.Ordinal].Code) return false;
            (links ??= []).Add(new(source, parent, columns[part.Ordinal].Name, Name(fk, 1)));
        }
        return true;
    }

    byte[] ReferenceIndex(string table, byte[] fk) => catalog.Single(r =>
        Short(r, 15) == 2 && Same(Name(r, 0), table) && Same(Name(r, 1), Name(fk, 6)));

    internal void CheckParent(ParentLink link, long value)
    {
        if (LockKey(link.Parent, new(link.Key, value), out bool found, out _) == null || !found)
            throw ReferenceError(link.Constraint, false);
    }

    internal void Replay(PointEdit edit)
    {
        // A peer may have moved the row, even when it only modified a
        // different slot on the same page. Always look up the current pointer.
        var heap = Table(edit.Table, true, indexOnly: true);
        int ordinal = Array.FindIndex(heap.Columns, c => Same(c.Name, edit.Key.Column));
        object key = heap.Columns[ordinal].Code == CeType.Int ? (object)checked((int)edit.Key.Key) : edit.Key.Key;
        var lookup = Lookup(heap, ordinal, new KeyRange(DbRangeOptions.Match, [key], null))
            ?? throw new DBConcurrencyException("Primary index changed during update.");
        var hit = ScanIndex(heap, lookup, bookmarks: edit.After == null).SingleOrDefault();
        if (hit.Values == null || !hit.Record.AsSpan().SequenceEqual(edit.Before))
            throw new DBConcurrencyException("Row changed during update.");
        if (edit.After == null) SaveIndexedDelete(heap, hit.Pointer, hit.Index, hit.Values);
        else SaveIndexedUpdate(heap, hit.Pointer, edit.After, ChangedIndexes(heap, hit.Values, edit.After) != null);
    }
}

public sealed partial class SqlCeConnection
{
    readonly List<IRowEdit> edits = [];
    internal bool PointWriter => file?.PointWriter == true;

    internal void ProtectParents(Sdf db, Heap heap, byte[] record, object[]? before = null)
    {
        var session = file!;
        if (session.ParentLinks == null) return;
        var after = heap.Decode(record);
        foreach (var link in session.ParentLinks)
        {
            object value = after[link.Source];
            if (value is DBNull || before != null && value.Equals(before[link.Source])) continue;
            long key = Convert.ToInt64(value);
            db.CheckParent(link, key);
            session.Shared.Locks.Read(session, link.Parent, IsolationLevel.RepeatableRead,
                settings.DefaultLockTimeout, false, false, key, true);
        }
    }

    internal bool ReserveIndexes(string table, List<string> indexes)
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
        var latest = new Sdf(version, settings);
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
