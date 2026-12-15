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
    internal bool CanMergeInsert(string table)
    {
        if (batches.TryGetValue(table, out var batch) && batch.Mergeable) return true;
        if (!HasTable(table) || HasTable(ObjectTable)) return false;
        var heap = Table(table, false, indexOnly: true);
        if (!CanMergeUpdates(table, heap)) return false;
        var primary = catalog.FirstOrDefault(r => Short(r, 15) == 2 && Short(r, 59) == 1 && Same(Name(r, 0), table));
        if (primary == null || ReadIndex(primary, heap.Columns).Parts is not [var part] ||
            heap.Columns[part.Ordinal].Code is not (CeType.Int or CeType.BigInt)) return false;
        if (batch != null) batch.Mergeable = true;
        return true;
    }

    internal bool CanMergeUpdates(string table, Heap heap)
    {
        if (table.StartsWith("__", StringComparison.Ordinal)) return false;
        return heap.RowVersionOrdinal < 0 && CanWriteLocally(table, heap.Columns);
    }

    internal void Replay(PointEdit edit)
    {
        // A peer may have moved the row, even when it only modified a
        // different slot on the same page. Always look up the current pointer.
        var heap = Table(edit.Table, true, pointWrite: true);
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
