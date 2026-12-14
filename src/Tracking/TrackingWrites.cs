using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

internal sealed partial class Sdf
{
    internal const string DeletedRows = "__sysOCSDeletedRows";
    internal const string SequenceTable = "__sysTxCommitSequence";
    internal long WriteBsn;
    internal Guid WriteContext;
    internal bool TrackingDirty;
    readonly Dictionary<string, TrackingDefinition?> tracked = new(StringComparer.OrdinalIgnoreCase);

    TrackingDefinition? ActiveTracking(Heap heap)
    {
        if (WriteBsn == 0) return null;
        if (!tracked.TryGetValue(heap.Name!, out var definition))
            tracked[heap.Name!] = definition = Tracking(heap.Name!);
        if (definition is { Options: TrackingOptions.None })
            throw new NotSupportedException("Upgrade legacy tracking before writing tracked rows.");
        return definition;
    }

    object ContextValue => WriteContext == Guid.Empty ? DBNull.Value : WriteContext;

    internal void Stamp(Heap heap, object[] row, bool insert)
    {
        int ordinal = heap.RowVersionOrdinal;
        if (ordinal >= 0)
        {
            if (insert && row[ordinal] is not DBNull)
                throw Identity.ReadOnly(heap.Columns[ordinal], false);
            // Row versions share the catalog counter. The header and field use opposite byte orders.
            int next = Int(pages[0], 24);
            byte[] version = new byte[8];
            WriteInt64BigEndian(version, next);
            WriteInt32LittleEndian(pages[0].AsSpan(24), checked(next + 1));
            Store(pages[0]);
            row[ordinal] = version;
        }
        var definition = ActiveTracking(heap);
        if (definition == null || !definition.Options.HasFlag(insert ? TrackingOptions.Insert : TrackingOptions.Update))
            return;
        int first = definition.FirstColumn;
        if (first < 0 || first > heap.Columns.Length - 3 ||
            !Same(heap.Columns[first].Name, "__sysChangeTxBsn") ||
            !Same(heap.Columns[first + 1].Name, "__sysInsertTxBsn") ||
            !Same(heap.Columns[first + 2].Name, "__sysTrackingContext"))
            throw new NotSupportedException("Unsupported change tracking layout.");
        row[first] = WriteBsn;
        if (insert) row[first + 1] = WriteBsn;
        row[first + 2] = ContextValue;
        // A batched insert can still fail uniqueness or foreign key checks.
        if (!insert) TrackingDirty = true;
    }

    internal void AcceptTrackedInsert(Heap heap)
    {
        if (ActiveTracking(heap)?.Options.HasFlag(TrackingOptions.Insert) == true) TrackingDirty = true;
    }

    void RecordDeletes(Heap heap, HashSet<int> removed)
    {
        var definition = ActiveTracking(heap);
        if (definition == null || !definition.Options.HasFlag(TrackingOptions.Delete)) return;
        int[] ordinals = definition.Type switch
        {
            TrackingKeyType.Guid => [Array.FindIndex(heap.Columns, c => c.RowGuid)],
            TrackingKeyType.PrimaryKey => heap.Indexes.Single(i => i.Primary).Parts.Select(p => (int)p.Ordinal).ToArray(),
            _ => throw new NotSupportedException("Unsupported tracking key.")
        };
        if (ordinals.Contains(-1)) throw new InvalidDataException("Missing ROWGUIDCOL.");
        var codec = new TombstoneCodec(definition.Type == TrackingKeyType.Guid
            ? null : ordinals.Select(i => heap.Columns[i]).ToArray());
        var deleted = Table(DeletedRows, true);
        var sequence = Table(SequenceTable, false);
        var commits = sequence.Rows.Select(sequence.Decode).ToDictionary(v => (long)v[0], v => (long)v[1]);
        var now = DateTime.UtcNow;
        foreach (int i in removed)
        {
            var values = heap.Decode(heap.Rows[i]);
            long insert = definition.FirstColumn > 0 && values[definition.FirstColumn + 1] is long bsn ? bsn : 0;
            if (insert == WriteBsn) continue;
            var key = codec.Pack(ordinals.Select(index => values[index]).ToArray());
            object inserted = insert == 0 && definition.FirstColumn > 0
                ? DBNull.Value : commits.GetValueOrDefault(insert, insert);
            deleted.Rows.Add(deleted.Encode([definition.Table, key, WriteBsn, inserted,
                now, ContextValue]));
            TrackingDirty = true;
        }
        Save(deleted);
    }

    // Work on a separate commit image so a failed publication can be retried
    // without adding a second BSN-to-CSN mapping to the pending transaction.
    internal Sdf CommitImage(SqlCeConnectionStringBuilder settings)
    {
        if (!TrackingDirty) return this;
        var result = CopyForWrite(settings);
        long csn = Math.Max(WriteBsn, checked(LastCsn + 1));
        if (csn != WriteBsn)
        {
            var sequence = result.Table(SequenceTable, true);
            sequence.Rows.Add(sequence.Encode([WriteBsn, csn, DateTime.UtcNow]));
            result.Save(sequence);
        }
        WriteInt64LittleEndian(result.pages[0].AsSpan(176), checked(csn + 1));
        result.Store(result.pages[0]);
        return result;
    }
}

public sealed partial class SqlCeConnection
{
    Sdf WritableCopy(Sdf current)
    {
        var result = current.CopyForWrite(settings);
        if ((transaction == null && !autocommitTracking) || !result.HasTable(Sdf.TrackingTable)) return result;
        result.WriteBsn = transaction?.CurrentTransactionBsn ?? ReserveBsn();
        if (result.WriteBsn == 0)
            throw new NotSupportedException("Start a new transaction after enabling tracking for the first time.");
        result.WriteContext = transaction?.TrackingContext ?? Guid.Empty;
        result.TrackingDirty = current.TrackingDirty;
        return result;
    }
}
