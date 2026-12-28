namespace System.Data.SqlServerCe;

public sealed partial class SqlCeConnection
{
    // One stack per transaction session. A null image marks a point before
    // the first write, when a read-committed peer may still publish changes.
    sealed record Savepoint(string Name, Sdf? Image, decimal? Last,
        (string Name, long Id)? Target, Dictionary<long, IdentityCounter> Counters,
        HashSet<long> Reseeded, Guid Context, int EditCount, int StatisticsCount)
    {
        internal Dictionary<long, IdentityCounter>? External;
        internal TemporaryChange? Temporary;
    }

    readonly List<Savepoint> savepoints = [];

    internal void ExecuteSavepoint(SqlCeTransaction? tx, string operation, string name)
    {
        CheckTransaction(tx);
        if (tx == null) throw new InvalidOperationException("Savepoints require an explicit transaction.");
        if (Cursors.Any()) throw new InvalidOperationException("Close active cursors before changing savepoints.");
        if (operation == "SAVEPOINT")
        {
            if (PointWriter && reserved.Count != 0) file!.Shared.Locks.FinishIdentities(this, TableLocks.CounterBoundary.Save);
            pending?.FlushInserts();
            var copy = pending == null ? null : WritableCopy(pending);
            savepoints.Add(new(name, copy, transactionIdentity, transactionTarget, new(reserved),
                new(reseeded), tx.TrackingContext, edits.Count, requestedStatistics?.Count ?? 0) { Temporary = temporaryChange });
            return;
        }

        int index = savepoints.FindLastIndex(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (index < 0) throw new InvalidOperationException($"Unknown savepoint '{name}'.");
        if (operation == "ROLLBACK")
        {
            var point = savepoints[index];
            temporaryChange = point.Temporary;
            if (requestedStatistics != null)
                requestedStatistics.RemoveRange(point.StatisticsCount, requestedStatistics.Count - point.StatisticsCount);
            if (PointWriter) file!.Shared.Locks.FinishIdentities(this, TableLocks.CounterBoundary.Restore);
            // Retain writer ownership and all acquired locks. The baseline
            // was refreshed when this session obtained the writer lock.
            pending = point.Image == null ? null : WritableCopy(point.Image);
            if (point.External != null)
            {
                pending ??= WritableCopy(database!);
                pending.RestoreCounters(point.External);
            }
            edits.RemoveRange(point.EditCount, edits.Count - point.EditCount);
            transactionIdentity = point.Last;
            transactionTarget = point.Target;
            reserved.Clear();
            foreach (var item in point.Counters) reserved.Add(item.Key, item.Value);
            reseeded.Clear();
            reseeded.UnionWith(point.Reseeded);
            tx.TrackingContext = point.Context;
            index++; // ROLLBACK TO keeps the named point available for reuse.
        }
        savepoints.RemoveRange(index, savepoints.Count - index);
    }
}
