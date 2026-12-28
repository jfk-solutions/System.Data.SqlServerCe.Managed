namespace System.Data.SqlServerCe;

internal sealed partial class Statement
{
    internal sealed record RowRequest(bool Update, bool NoWait, bool Skip);
    RowRequest? rowRequest;

    void SetRowRequest(bool update, bool noWait, bool skip)
    {
        if (noWait && skip || !Same(tokens[0], "SELECT") ||
            tokens.Skip(1).Any(t => t.ToUpperInvariant() is "SELECT" or "JOIN" or "UNION" or
                "EXCEPT" or "INTERSECT" or "APPLY" or "GROUP" or "OFFSET" or "DISTINCT"))
            throw Syntax();
        if (update && command.EffectiveTransaction == null)
            throw new InvalidOperationException("An update reservation requires an explicit transaction.");
        if (command.EffectiveTransaction is { IsolationLevel: not IsolationLevel.ReadCommitted })
            throw new NotSupportedException("Locking reads require ReadCommitted isolation.");
        rowRequest = new(update, noWait, skip);
    }

    IEnumerable<Row> ClaimRows(Sdf db, Heap heap, IEnumerable<Row> rows, int limit)
    {
        int ordinal = db.ReservationKey(heap);
        if (limit == 0) return [];
        // Evaluate SQL outside the lock manager. Decide the whole request
        // atomically so a later NOWAIT conflict cannot leave earlier claims.
        var candidates = (rowRequest!.Skip ? rows : rows.Take(limit)).ToArray();
        var keys = new long[candidates.Length];
        for (int i = 0; i < keys.Length; i++)
            keys[i] = Convert.ToInt64(candidates[i].Values[ordinal]);
        var selected = command.ExecutionConnection.ClaimRows(heap.Name!, keys, limit, rowRequest);
        if (selected == null) throw new RefreshQueryException();
        return selected.Select(i => candidates[i]);
    }
}

internal sealed partial class Sdf
{
    internal int ReservationKey(Heap heap)
    {
        foreach (var row in catalog)
        {
            if (Short(row, 15) != 2 || Short(row, 59) != 1 || !Same(Name(row, 0), heap.Name!)) continue;
            if (ReadParts(row, heap.Columns) is [var part] &&
                heap.Columns[part.Ordinal].Code is CeType.Int or CeType.BigInt) return part.Ordinal;
        }
        throw new NotSupportedException("Locking reads require a single INT or BIGINT primary key.");
    }
}

public sealed partial class SqlCeConnection
{
    internal List<int>? ClaimRows(string table, long[] keys, int limit, Statement.RowRequest request) =>
        file!.Shared.Locks.Claim(this, table, keys, limit, request);

    sealed partial class TableLocks
    {
        internal List<int>? Claim(SqlCeConnection owner, string table, long[] keys, int limit, Statement.RowRequest request)
        {
            var session = owner.file!;
            var selected = new List<int>(Math.Min(keys.Length, limit));
            lock (this)
            {
                long deadline = Environment.TickCount64 + (request.NoWait ? 0 : owner.settings.DefaultLockTimeout);
                while (true)
                {
                    if (session.Shared.Version != owner.database!.Version) return null;
                    selected.Clear();
                    bool retry = false;
                    for (int i = 0; i < keys.Length && selected.Count < limit; i++)
                    {
                        long key = keys[i];
                        if (OtherWrite(session.Number, table, key) != null ||
                            OtherReservation(session.Number, table, key, request.Update || request.Skip, false))
                        {
                            if (request.Skip) continue;
                            Wait(session, deadline, table, "u lock (x blocks)");
                            retry = true;
                            break;
                        }
                        selected.Add(i);
                    }
                    if (retry) continue;
                    if (request.Update && selected.Count > 0)
                    {
                        var held = Held(session.Number, table);
                        var writes = writers.GetValueOrDefault(session.Number)?.GetValueOrDefault(table);
                        foreach (int i in selected)
                        {
                            held.Reserve(keys[i], false);
                            Retain(session, table, keys[i], writes);
                        }
                    }
                    return selected;
                }
            }
        }
    }
}
