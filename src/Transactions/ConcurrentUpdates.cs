namespace System.Data.SqlServerCe;

// Keep the encoded before/after pair. Re-evaluating the SET expression at
// commit could produce a different value from the one seen by this session.
internal sealed record PointEdit(string Table, PointLock Key, byte[] Before, byte[]? After);

internal sealed partial class Sdf
{
    internal bool CanMergeUpdates(string table, Heap heap)
    {
        if (table.StartsWith("__", StringComparison.Ordinal)) return false;
        // Secondary index pages can conflict even for distinct primary keys.
        return heap.RowVersionOrdinal < 0 && CanWriteLocally(table, heap.Columns) &&
            !catalog.Any(r => Short(r, 15) == 2 && Short(r, 59) != 1 && Same(Name(r, 0), table));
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
        else SaveIndexedUpdate(heap, hit.Pointer, hit.Values, edit.After);
    }
}

public sealed partial class SqlCeConnection
{
    readonly List<PointEdit> edits = [];
    internal bool PointWriter => file?.PointWriter == true;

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
            while (applied < points[i].EditCount) next.Replay(edits[applied++]);
            points[i] = points[i] with { Image = next };
            next = WritableCopy(next);
        }
        while (applied < edits.Count) next.Replay(edits[applied++]);
        CheckSize(next.Length);
        for (int i = 0; i < points.Length; i++) savepoints[i] = points[i];
        database = latest;
        pending = next;
    }
}
