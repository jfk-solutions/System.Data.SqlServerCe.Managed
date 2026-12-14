namespace System.Data.SqlServerCe;

public partial class SqlCeResultSet
{
    bool dynamicScan;

    // Do not refresh getters. The current row and any pending edits stay
    // buffered until the caller asks the cursor to navigate again.
    private protected override void RefreshRows()
    {
        if (IsClosed || binding.Revision == null || Sensitivity == ResultSetSensitivity.Insensitive) return;
        lock (connection.TransactionGate)
        {
            var db = connection.Snapshot(transaction, false);
            if (binding.Revision == db.Revision) return;
            var slots = binding.Slots(db, table.TableName);
            var heap = db.Table(table.TableName, false, Index == null ? null : new List<int>());
            if (!heap.Columns.SequenceEqual(binding.Columns)) throw new DBConcurrencyException("Table schema changed.");

            // Scrollable SQL queries retain their original keyset even when an
            // update changes the filter or the ORDER BY value. Table scans also
            // discover new records and reapply their active index range.
            var previous = binding.Rows;
            var old = new Dictionary<long, DataRow>(previous.Count);
            for (int i = 0; i < previous.Count; i++) old.Add(previous[i].Id, table.Rows[i]);
            IEnumerable<int> indices = dynamicScan
                ? Enumerable.Range(0, heap.Rows.Count)
                : previous.Select(row => slots.Find(row.Id, heap.Rows.Count)).Where(i => i >= 0);
            IEnumerable<(SourceRow Source, object[] Values, byte[]? Key)> rows;
            if (Index is { } cursor)
                rows = db.ScanIndex(heap, cursor).Select(entry =>
                    (new SourceRow(slots.Id(entry.Index), heap.Rows[entry.Index]), entry.Values, (byte[]?)entry.Key));
            else
                rows = indices.Select(i => (Source: new SourceRow(slots.Id(i), heap.Rows[i]),
                        Values: heap.Decode(heap.Rows[i])))
                    .Where(row => !dynamicScan || binding.Scan == null || binding.Scan(row.Values))
                    .Select(row => (row.Source, binding.Ordinals.Select(i => row.Values[i]).ToArray(), (byte[]?)null));
            var refreshed = rows.ToArray();
            var positions = new Dictionary<long, int>(refreshed.Length);
            for (int i = 0; i < refreshed.Length; i++) positions.Add(refreshed[i].Source.Id, i);

            // If the current row disappeared, continue after its predecessor.
            int resume = -1;
            for (int i = Math.Min(position, previous.Count - 1); i >= 0; i--)
            {
                if (!positions.TryGetValue(previous[i].Id, out int found)) continue;
                resume = found;
                break;
            }
            if (position == previous.Count) resume = refreshed.Length;
            reader.Close();
            for (int i = previous.Count - 1; i >= 0; i--)
                if (!positions.ContainsKey(previous[i].Id)) table.Rows.RemoveAt(i);
            previous.Clear();
            for (int i = 0; i < refreshed.Length; i++)
            {
                var (source, values, key) = refreshed[i];
                if (!old.TryGetValue(source.Id, out var row)) row = table.NewRow();
                else if (table.Rows[i] != row) table.Rows.Remove(row);
                row.ItemArray = values;
                if (key != null) Index!.Remember(row, key);
                if (row.RowState == DataRowState.Detached) table.Rows.InsertAt(row, i);
                previous.Add(source);
            }
            binding.Revision = db.Revision;
            ResetReader();
            while (position < resume && Advance()) { }
        }
    }
}
