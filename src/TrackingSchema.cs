using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

public sealed partial class SqlCeChangeTracking
{
    void Change(string table, Action<Sdf> action, bool allowLegacy = false)
    {
        ArgumentException.ThrowIfNullOrEmpty(table);
        lock (connection.TransactionGate)
        {
            Snapshot(allowLegacy);
            using var write = connection.BeginWrite(transaction, table);
            var db = connection.Snapshot(transaction, true);
            action(db);
            connection.Apply(db);
        }
    }

    public void EnableTracking(string tableName, TrackingKeyType trackingKeyType, TrackingOptions trackingOptions)
    {
        if (trackingKeyType is not (TrackingKeyType.Guid or TrackingKeyType.PrimaryKey))
            throw new ArgumentOutOfRangeException(nameof(trackingKeyType));
        if (trackingOptions is <= TrackingOptions.None or >= TrackingOptions.Max)
            throw new ArgumentOutOfRangeException(nameof(trackingOptions));
        Change(tableName, db => db.EnableTracking(tableName, trackingKeyType, trackingOptions));
    }

    public void DisableTracking(string tableName) => Change(tableName, db => db.DisableTracking(tableName), allowLegacy: true);
}

internal sealed partial class Sdf
{
    internal void CheckSystemWrite(string name, bool insert, bool delete, bool ddl)
    {
        if (!catalog.Any(r => Short(r, 15) == 1 && (r[13] & 1) != 0 && Same(Name(r, 1), name))) return;
        if (ddl) throw new SqlCeException(new SqlCeError(28605, -2147467259,
            $"DDL operations are not allowed on a system table. [ Table name = {name} ]", [name, "", ""]));
        string verb = insert ? "added to" : delete ? "deleted from" : "updated in";
        throw new SqlCeException(new SqlCeError(insert ? 25542 : delete ? 25544 : 25543, -2147467259,
            $"Data cannot be {verb} a system table or a schema information view. [ Name of read-only table = {name} ]",
            [name, "", ""]));
    }

    void CreateTrackingTables()
    {
        if (HasTable(TrackingTable)) return;
        CreateTable(TrackingTable,
            [new("__sysTName", CeType.NVarChar, 258, 0, false),
             new("__sysTrackOpt", CeType.Int, 4, 0, true),
             new("__sysTrackType", CeType.Int, 4, 4, true),
             new("__sysTrackColOrd", CeType.Int, 4, 8, true)],
            [new(TrackingTable + "_PK", true, ["__sysTName"])], [], system: true);
        CreateTable(SequenceTable,
            [new("__sysTxBsn", CeType.BigInt, 8, 0, false),
             new("__sysTxCsn", CeType.BigInt, 8, 8, false),
             new("__sysCommitTime", CeType.DateTime, 8, 16, true)],
            [new(SequenceTable + "_PK", true, ["__sysTxCsn"]),
             new(SequenceTable + "_Index", false, ["__sysTxBsn"], Unique: false, Constraint: false)], [], system: true);
        CreateTable(DeletedRows,
            [new("__sysTName", CeType.NVarChar, 258, 0, false),
             new("__sysRK", CeType.VarBinary, 8000, 1, false),
             new("__sysDeleteTxBsn", CeType.BigInt, 8, 0, false),
             new("__sysInsertTxCsn", CeType.BigInt, 8, 8, true),
             new("__sysDeletedTime", CeType.DateTime, 8, 16, true),
             new("__sysTrackingContext", CeType.UniqueIdentifier, 16, 24, true)],
            [new(DeletedRows + "_PK", true, ["__sysTName", "__sysRK", "__sysDeleteTxBsn"])], [], system: true);
    }

    internal void EnableTracking(string name, TrackingKeyType type, TrackingOptions options)
    {
        if (!HasTable(name))
            throw new SqlCeException(new SqlCeError(27763, -2147217917,
                $"The specified table does not exist. [ name = {name} ]", [name, "", ""]));
        if (Tracking(name) != null)
            throw new SqlCeException(new SqlCeError(25148, -2147217917,
                $"The table is already being tracked for changes. [ Table name = {name} ]", [name, "", ""]));
        var heap = Table(name, true);
        if (type == TrackingKeyType.Guid ? !heap.Columns.Any(c => c.RowGuid) : !heap.Indexes.Any(ix => ix.Primary))
            throw new SqlCeException(new SqlCeError(29010, -2147217917,
                $"The table does not have a primary key. [ Table name = {name} ]", [name, "", ""]));
        name = Name(catalog.Single(r => Short(r, 15) == 1 && Same(Name(r, 1), name)), 1);
        CreateTrackingTables();
        int first = 0;
        if ((options & (TrackingOptions.Insert | TrackingOptions.Update)) != 0)
        {
            first = heap.Columns.Length;
            AppendColumns(name,
                [new("__sysChangeTxBsn", CeType.BigInt, 8, 0, true),
                 new("__sysInsertTxBsn", CeType.BigInt, 8, 8, true),
                 new("__sysTrackingContext", CeType.UniqueIdentifier, 16, 16, true)], system: true);
        }
        var registry = Table(TrackingTable, true);
        registry.Rows.Add(registry.Encode([name, (int)options << 4, (int)type, first]));
        Save(registry);
    }

    internal void DisableTracking(string name)
    {
        if (!HasTable(TrackingTable))
            throw new SqlCeException(new SqlCeError(0, -2147217865,
                $"The specified table does not exist. [ {TrackingTable} ]", [TrackingTable, "", ""]));
        var definition = Tracking(name);
        if (definition == null) return;
        int first = definition.FirstColumn;
        if (first > 0)
        {
            ValidateCatalog();
            var old = Table(name, true);
            if (old.Columns.Length < first + 3 || !Same(old.Columns[first].Name, "__sysChangeTxBsn") ||
                !Same(old.Columns[first + 1].Name, "__sysInsertTxBsn") ||
                !Same(old.Columns[first + 2].Name, "__sysTrackingContext") ||
                !old.Columns.Skip(first).Take(3).All(c => c.SystemColumn && !c.Variable && !c.Bit))
                throw new NotSupportedException("Unsupported change tracking layout.");

            // Removing the three fixed fields shifts later fixed offsets. Bit
            // and variable columns use independent positions in their sections.
            int bytes = old.Columns.Skip(first).Take(3).Sum(c => c.Size);
            var columns = old.Columns[..first].Concat(old.Columns.Skip(first + 3).Select(c =>
                c.Variable || c.Bit ? c : c with { Position = c.Position - bytes })).ToArray();
            var objects = catalog.Where(r => Short(r, 15) != 1 && Same(Name(r, 0), name)).ToArray();
            foreach (var r in objects)
            {
                int kind = Short(r, 15);
                if (kind == 4)
                {
                    int ordinal = Short(r, 25);
                    if (ordinal < first) continue;
                    if (ordinal < first + 3) { catalog.Remove(r); continue; }
                    WriteUInt16LittleEndian(r.AsSpan(25), checked((ushort)(ordinal - 3)));
                    WriteUInt16LittleEndian(r.AsSpan(53), checked((ushort)columns[ordinal - 3].Position));
                    continue;
                }
                if (kind == 2 || kind == 8 && Int(r, 61) == 2)
                {
                    int offset = kind == 2 ? 79 : 89;
                    int start = 93 + (Short(r, offset) & 32767);
                    int end = 93 + (Short(r, offset + 2) & 32767);
                    if (end > r.Length || start >= end || (end - start) % 20 != 0)
                        throw new InvalidDataException("Invalid key descriptor.");
                    for (int i = start; i < end; i += 20)
                    {
                        int descriptor = Int(r, i);
                        int ordinal = descriptor & 4095;
                        if (ordinal < first) continue;
                        if (ordinal < first + 3 || ordinal >= old.Columns.Length)
                            throw new NotSupportedException("Cannot remove a tracking field used by a key.");
                        WriteInt32LittleEndian(r.AsSpan(i), descriptor - 3);
                    }
                }
            }
            var reduced = new Heap(columns, [], old.Root)
            {
                Name = name, LongValues = old.LongValues,
                Indexes = objects.Where(r => Short(r, 15) == 2).Select(r => ReadIndex(r, columns)).ToArray()
            };
            foreach (var row in old.Rows)
            {
                var values = old.Decode(row);
                reduced.Rows.Add(reduced.Encode([.. values[..first], .. values[(first + 3)..]]));
            }
            Save(reduced);
            SaveCatalog(Int(pages[0], 24));
        }
        ClearTracking(name);
    }

    internal void ClearTracking(string name)
    {
        foreach (var table in new[] { TrackingTable, DeletedRows })
        {
            var heap = Table(table, true);
            if (heap.Rows.RemoveAll(r => Same((string)heap.Decode(r)[0], name)) > 0) Save(heap);
        }
    }
}
