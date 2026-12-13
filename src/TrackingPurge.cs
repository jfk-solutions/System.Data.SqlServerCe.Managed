namespace System.Data.SqlServerCe;

public enum PurgeType { None, TimeBased, CsnBased, Max }

public sealed partial class SqlCeChangeTracking
{
    public void PurgeTombstoneTableData(string tableName, PurgeType pType, long retentionValue)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        Purge(tableName, pType, retentionValue);
    }

    public void PurgeTransactionSequenceData(PurgeType pType, long retentionValue) =>
        Purge(null, pType, retentionValue);

    void Purge(string? table, PurgeType pType, long retentionValue)
    {
        if (pType is not (PurgeType.TimeBased or PurgeType.CsnBased))
            throw new ArgumentOutOfRangeException(nameof(pType));
        if (retentionValue is < 0 or > uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(retentionValue));
        string target = table == null ? Sdf.SequenceTable : Sdf.DeletedRows;
        if (pType == PurgeType.TimeBased && retentionValue > 1000)
        {
            string name = table ?? target;
            var error = new SqlCeError(25149, -2147217917,
                "The specified retention period is invalid. The retention period cannot be more than 1000 days. " +
                $"[ Table name = {name}, Retention period = {retentionValue} ]", [name, "", ""]);
            error.NumericErrorParameters[0] = unchecked((int)retentionValue);
            throw new SqlCeException(error);
        }
        lock (connection.TransactionGate)
        {
            Snapshot();
            using var write = connection.BeginWrite(transaction, target, delete: true, maintenance: true);
            var db = connection.Snapshot(transaction, true);
            if (db.PurgeTracking(table, pType, retentionValue)) connection.Apply(db);
        }
    }
}

internal sealed partial class Sdf
{
    internal bool PurgeTracking(string? table, PurgeType type, long retention)
    {
        bool sequence = table == null;
        string target = sequence ? SequenceTable : DeletedRows;
        if (!HasTable(target))
        {
            if (sequence) return false;
            throw new SqlCeException(new SqlCeError(0, -2147217865,
                $"The specified table does not exist. [ {target} ]", [target, "", ""]));
        }
        if (table != null)
        {
            if (!HasTable(table))
                throw new SqlCeException(new SqlCeError(27763, -2147217917,
                    $"The specified table does not exist. [ name = {table} ]", [table, "", ""]));
            if (Tracking(table) == null)
                throw new SqlCeException(new SqlCeError(28543, -2147217917,
                    $"The table is not a tracked table. [ Table name = {table} ]", [table, "", ""]));
        }
        if (retention == 0) return false;
        var heap = Table(target, true);
        var cutoff = type == PurgeType.TimeBased ? DateTime.UtcNow.AddDays(-retention) : default;
        Dictionary<long, long>? commits = null;
        if (!sequence && type == PurgeType.CsnBased)
        {
            var mapping = Table(SequenceTable, false);
            commits = mapping.Rows.Select(mapping.Decode).ToDictionary(v => (long)v[0], v => (long)v[1]);
        }
        if (sequence && HasTable(DeletedRows))
        {
            var deleted = Table(DeletedRows, false);
            foreach (var item in deleted.Rows)
            {
                var row = deleted.Decode(item);
                if (type == PurgeType.CsnBased ? (long)row[2] < retention : (DateTime)row[4] < cutoff)
                    throw new InvalidOperationException("The retention clean-up sequence is invalid. For the specified input range, clean up the tombstone table prior to cleaning up the transaction table history.");
            }
        }
        var removed = new HashSet<int>();
        for (int i = 0; i < heap.Rows.Count; i++)
        {
            var row = heap.Decode(heap.Rows[i]);
            if (table != null && !Same((string)row[0], table)) continue;
            if (type == PurgeType.TimeBased)
            {
                if (row[sequence ? 2 : 4] is DateTime time && time < cutoff) removed.Add(i);
            }
            else
            {
                long id = (long)row[sequence ? 1 : 2];
                if ((commits?.GetValueOrDefault(id, id) ?? id) <= retention) removed.Add(i);
            }
        }
        if (removed.Count == 0) return false;
        DeleteRows(heap, removed);
        Save(heap);
        return true;
    }
}
