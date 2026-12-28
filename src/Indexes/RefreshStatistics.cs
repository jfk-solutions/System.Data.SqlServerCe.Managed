using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    // Only the connection's immutable committed image is eligible. A new
    // publication gets a fresh cache, even when it reuses the same pages.
    HashSet<(int Owner, string Index)>? currentStatistics;

    internal bool MayNeedStatistics(Heap heap, IndexCursor? cursor = null)
    {
        if (heap.StatisticsOwner is not int owner) return false;
        var root = pages.Read(owner);
        return root.Length == Size && (uint)Int(root, 380) > 500u + (uint)Int(root, 388) / 5 &&
            (cursor == null || currentStatistics?.Contains((owner, cursor.Name)) != true);
    }

    internal IEnumerable<IndexCursor> CoveringStatistics(Heap heap, bool[] used)
    {
        int ordinal = Array.IndexOf(used, true);
        if (ordinal >= 0 && Array.IndexOf(used, true, ordinal + 1) >= 0) yield break;
        foreach (var cursor in ColumnStatistics(heap, ordinal)) yield return cursor;
    }

    internal IEnumerable<IndexCursor> ColumnStatistics(Heap heap, int ordinal)
    {
        foreach (var row in catalog)
        {
            if (Short(row, 15) != 2 || !Same(Name(row, 0), heap.Name!)) continue;
            IndexPart[] parts;
            try { parts = ReadParts(row, heap.Columns); }
            catch (NotSupportedException) { continue; }
            if (parts is not [var part] || ordinal >= 0 && ordinal != part.Ordinal ||
                !FixedStatisticsType(heap.Columns[part.Ordinal].Code)) continue;
            string name = Name(row, 1);
            if (currentStatistics?.Contains((heap.StatisticsOwner!.Value, name)) != true)
                yield return new IndexCursor(name, parts, heap.Columns, null);
        }
    }

    internal Sdf? RefreshStatistics(List<(Heap Heap, IndexCursor Cursor)> candidates, SqlCeConnectionStringBuilder settings)
    {
        Sdf? copy = null;
        foreach (var (heap, cursor) in candidates)
            RefreshIndex(heap, cursor, settings, ref copy);
        if (copy != null) copy.SaveCatalog(Int(copy.pages[0], 24));
        return copy;
    }

    void RefreshIndex(Heap heap, IndexCursor cursor, SqlCeConnectionStringBuilder settings, ref Sdf? copy)
    {
        if (heap.Name == null || heap.Name.StartsWith("__", StringComparison.Ordinal) ||
            heap.StatisticsOwner is not int owner) return;
        int descriptor = catalog.FindIndex(r => Short(r, 15) == 2 && Same(Name(r, 0), heap.Name) &&
            Same(Name(r, 1), cursor.Name));
        if (descriptor < 0) return;
        var row = catalog[descriptor];
        int offset = 93 + (Short(row, 81) & 32767);
        int end = 93 + (Short(row, 83) & 32767);
        if (end != row.Length || end - offset < 16) return;
        var field = row.AsSpan(offset);
        ReadOnlySpan<byte> payload = Int(field, 0) > 248
            ? new LargeValues(this, pages[1027]).Read(field) : field[8..];
        var column = heap.Columns[cursor.Parts[0].Ordinal];
        int kind = StatisticsKind(column.Code);
        if (payload.Length < 68 || Int(payload, 44) != kind || ReadUInt16LittleEndian(payload[22..]) != 1)
            return;
        var root = pages.Read(owner);
        int changes = Int(root, 380), count = Int(root, 388);
        if (count <= 0 || unchecked((uint)(changes - Int(payload, 24))) <= 500u + (uint)count / 5)
        {
            if (committed != null) (currentStatistics ??= []).Add((owner, cursor.Name));
            return;
        }

        if (heap.IndexOwner == null) heap = Table(heap.Name, false, indexOnly: true);
        var scan = new IndexCursor(cursor.Name, cursor.Parts, heap.Columns, null);
        var keys = new IndexReader(this, heap, scan, false, null).FixedKeys();
        if (keys.Count != count) throw new InvalidDataException("Inconsistent index row count.");
        if (copy == null)
        {
            copy = CopyForWrite(settings);
            copy.ValidateCatalog();
        }
        copy.ReleaseStatistics(row);
        var fresh = new byte[offset + 76];
        row.AsSpan(0, offset).CopyTo(fresh);
        WriteInt16LittleEndian(fresh.AsSpan(offset + 30), 1);
        WriteInt32LittleEndian(fresh.AsSpan(offset + 32), changes);
        WriteInt32LittleEndian(fresh.AsSpan(offset + 52), kind);
        if (column.Code == CeType.Numeric)
        {
            fresh[offset + 56] = column.Precision;
            fresh[offset + 57] = column.Scale;
        }
        WriteInt32LittleEndian(fresh.AsSpan(offset + 64), 1);
        copy.catalog[descriptor] = fresh;
        copy.WriteFixedStatistics(descriptor, keys, cursor.Parts[0].Descending, heap.Columns[cursor.Parts[0].Ordinal].Code);
    }
}

public sealed partial class SqlCeConnection
{
    sealed partial class TableLocks
    {
        internal bool TryReserveStatistics(Session session, Sdf source, int users)
        {
            if (!Monitor.TryEnter(this)) return false;
            try
            {
                if (writers.Count != 0 || readers.Count != 0 || session.Shared.Users != users ||
                    session.Shared.Version != source.Version)
                    return false;
                exclusiveWriter = session.Number;
                writers.Add(session.Number, new(StringComparer.OrdinalIgnoreCase));
                session.Writing = true;
                return true;
            }
            finally { Monitor.Exit(this); }
        }
    }

    // Keep only names across commands. A materialized scan can own the whole
    // table, and a predicate cursor can retain parameter values.
    List<(string Table, string Index)>? requestedStatistics;
    Sdf? statisticsSource;

    internal void RefreshStatistics(Sdf source, List<(Heap Heap, IndexCursor Cursor)> candidates)
    {
        if (ReadOnly || source != database || file is not { Writing: false } session) return;
        if (transaction != null)
        {
            if (parent == null || session.Shared.Users != 2 || pending != null) return;
            statisticsSource ??= source;
            if (source != statisticsSource) return;
            requestedStatistics ??= [];
            foreach (var (heap, cursor) in candidates)
            {
                var key = (heap.Name!, cursor.Name);
                if (!requestedStatistics.Contains(key)) requestedStatistics.Add(key);
            }
            return;
        }
        if (session.Shared.Users != 1) return;
        var copy = PrepareStatistics(source, candidates, session, 1);
        if (copy == null) return;
        using var scope = new WriteScope(this);
        Apply(copy);
    }

    void CommitStatistics()
    {
        if (requestedStatistics is not { Count: > 0 } requests || statisticsSource is not { } source ||
            database != source || file is not { Writing: false } session || session.Shared.Users != 2 ||
            session.Shared.Version != source.Version) return;
        List<(Heap, IndexCursor)> candidates = [];
        foreach (var (table, index) in requests)
        {
            var heap = source.Table(table, false, indexOnly: true);
            candidates.Add((heap, source.OpenIndex(heap, index, null)));
        }
        pending = PrepareStatistics(source, candidates, session, 2);
    }

    // Build on the pre-statement image. The caller publishes this fork with
    // the row change, so failed statements discard both changes together.
    internal Sdf? WriteStatistics(Sdf statement, List<(Heap Heap, IndexCursor Cursor)> candidates)
    {
        if (file is not { Writing: true } session || session.Shared.Users != (parent == null ? 1 : 2) ||
            session.Shared.Version != database!.Version) return null;
        var source = pending ?? database;
        if (candidates.Count == 1 && !source.MayNeedStatistics(candidates[0].Heap, candidates[0].Cursor)) return null;
        var copy = BuildStatistics(source, candidates);
        if (copy == null) return null;
        copy.WriteBsn = statement.WriteBsn;
        copy.WriteContext = statement.WriteContext;
        copy.TrackingDirty = statement.TrackingDirty;
        return copy;
    }

    // A missed lookup can still refresh a histogram. If a peer commits first,
    // the observation is stale and there is no row change to replay.
    sealed class StatisticsOnly : IRowEdit
    {
        internal static readonly StatisticsOnly Instance = new();
        public void Replay(Sdf db) { }
    }

    internal void ApplyStatistics(Sdf db) => Apply(db, PointWriter ? StatisticsOnly.Instance : null);

    Sdf? BuildStatistics(Sdf source, List<(Heap Heap, IndexCursor Cursor)> candidates)
    {
        Sdf? copy;
        try
        {
            copy = source.RefreshStatistics(candidates, settings);
            if (copy == null) return null;
            CheckSize(copy.Length);
        }
        catch (NotSupportedException) { return null; }
        catch (SqlCeException error) when (error.NativeError == 25104) { return null; }
        return copy;
    }

    Sdf? PrepareStatistics(Sdf source, List<(Heap Heap, IndexCursor Cursor)> candidates, Session session, int users)
    {
        var copy = BuildStatistics(source, candidates);
        if (copy == null) return null;
        // Do the expensive work against the original immutable snapshot.
        // Never wait behind a writer or publish statistics over a newer commit.
        return session.Shared.Locks.TryReserveStatistics(session, source, users) ? copy : null;
    }
}
