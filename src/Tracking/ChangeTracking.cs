using System.Text;
using static System.Buffers.Binary.BinaryPrimitives;

namespace System.Data.SqlServerCe;

[Flags]
public enum TrackingOptions { None = 0, Insert = 1, Update = 2, Delete = 4, All = 7, Max = 8 }
public enum TrackingKeyType { None, PrimaryKey, Guid, Max }

public sealed partial class SqlCeChangeTracking : IDisposable
{
    readonly SqlCeConnection connection;
    readonly SqlCeTransaction? transaction;
    bool disposed;

    public SqlCeChangeTracking(SqlCeConnection connection)
    {
        this.connection = connection ?? throw new ArgumentNullException("Connection");
        if (connection.State != ConnectionState.Open)
            throw new InvalidOperationException("SqlCeChangeTracking requires an open and available Connection.");
    }

    public SqlCeChangeTracking(SqlCeTransaction transaction)
    {
        this.transaction = transaction ?? throw new ArgumentNullException("Transaction");
        connection = transaction.ActiveSession ?? throw Completed();
    }

    static InvalidOperationException Completed() => new("This Transaction has completed; it is no longer usable.");

    public void Dispose() => Dispose(true);
    public void Dispose(bool disposing) => disposed = true;

    Sdf Snapshot(bool allowLegacy = false)
    {
        if (disposed || transaction != null && transaction.ActiveSession != connection) throw Completed();
        var snapshot = connection.TrackingSnapshot(transaction);
        if (!allowLegacy) snapshot.RequireCurrentTracking();
        return snapshot;
    }

    public long GetLastCommittedCsn()
    {
        lock (connection.TransactionGate)
        {
            Snapshot();
            return connection.CommittedCsn;
        }
    }

    public bool GetTrackingOptions(string tableName, out TrackingOptions trackingOptions)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        lock (connection.TransactionGate)
        {
            var db = Snapshot();
            if (!db.HasTable(tableName))
                throw new SqlCeException(new SqlCeError(27763, -2147217917,
                    $"The specified table does not exist. [ name = {tableName} ]", [tableName, "", ""]));
            trackingOptions = db.Tracking(tableName)?.Options ?? TrackingOptions.None;
            return trackingOptions != TrackingOptions.None;
        }
    }

    public byte[] PackTombstoneKey(string tableName, object[] columnValues)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        if (columnValues == null || columnValues.Length == 0) throw new ArgumentNullException(nameof(columnValues));
        lock (connection.TransactionGate) return Snapshot().TombstoneKey(tableName).Pack(columnValues);
    }

    public object[] UnpackTombstoneKey(string tableName, byte[] tombstoneKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(tableName);
        ArgumentNullException.ThrowIfNull(tombstoneKey);
        lock (connection.TransactionGate) return Snapshot().TombstoneKey(tableName).Unpack(tombstoneKey);
    }
}

internal sealed record TrackingDefinition(string Table, TrackingOptions Options, TrackingKeyType Type, int FirstColumn);

internal sealed partial class Sdf
{
    internal const string TrackingTable = "__sysOCSTrackedObjects";
    internal bool HasTable(string table)
    {
        Span<char> name = stackalloc char[129];
        foreach (var row in catalog)
        {
            if (Short(row, 15) != 1) continue;
            var bytes = NameBytes(row, 1, out var encoding);
            if (encoding.GetCharCount(bytes) > name.Length)
            {
                if (Same(Name(row, 1), table)) return true;
                continue;
            }
            int count = encoding.GetChars(bytes, name);
            ReadOnlySpan<char> decoded = name[..count];
            if (decoded.TrimEnd('\0').Equals(table, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
    internal long LastCsn => HasTable("__sysTxCommitSequence")
        ? Math.Max(0, ReadInt64LittleEndian(pages[0].AsSpan(176)) - 1) : 0;

    internal TrackingDefinition? Tracking(string table)
    {
        if (!HasTable(TrackingTable)) return null;
        var metadata = Table(TrackingTable, false);
        foreach (var row in metadata.Rows)
        {
            var values = metadata.Decode(row);
            if (!Same((string)values[0], table)) continue;
            return new((string)values[0], (TrackingOptions)((int)values[1] >> 4), (TrackingKeyType)values[2], (int)values[3]);
        }
        return null;
    }

    internal TombstoneCodec TombstoneKey(string table)
    {
        if (!HasTable(table)) throw new ArgumentException($"The specified table {table} does not exist.");
        if (!HasTable(TrackingTable))
            throw new SqlCeException(new SqlCeError(0, -2147217865,
                $"The specified table does not exist. [ {TrackingTable} ]", [TrackingTable, "", ""]));
        var tracking = Tracking(table) ?? throw new InvalidOperationException("Tracking is disabled for this table.");
        if (tracking.Type == TrackingKeyType.Guid) return new(null);
        if (tracking.Type != TrackingKeyType.PrimaryKey) throw new NotSupportedException("Unsupported tracking key.");
        var columns = Table(table, false).Columns;
        var index = catalog.Single(r => Short(r, 15) == 2 && Same(Name(r, 0), table) && Short(r, 59) == 1);
        return new(ReadParts(index, columns).Select(p => columns[p.Ordinal]).ToArray());
    }
}

internal sealed class TombstoneCodec(Column[]? columns)
{
    internal byte[] Pack(object[] columnValues)
    {
        int count = columns?.Length ?? 1;
        if (columnValues.Length != count) throw new ArgumentException($"Expected {count} key values.");
        for (int i = 0; i < count; i++)
            if (columnValues[i] == null) throw new ArgumentNullException($"columnValues[{i}]");
        if (columns == null) return ((Guid)columnValues[0]).ToByteArray();
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(count);
        for (int i = 0; i < count; i++)
        {
            var column = columns[i];
            object value = columnValues[i];
            if (!column.Type.IsInstanceOfType(value)) throw new InvalidCastException();
            byte[] data;
            if (value is string text) data = Encoding.Unicode.GetBytes(text);
            else if (value is byte[] bytes) data = bytes;
            else if (value is bool bit) data = [bit ? (byte)1 : (byte)0, 0];
            else
            {
                data = new byte[column.Size];
                // The public CE packer scales the unsigned decimal coefficient for money.
                if (column.Code == CeType.Money)
                {
                    var bits = decimal.GetBits((decimal)value);
                    value = new decimal(bits[0], bits[1], bits[2], false, 0);
                }
                column.Encode(data, value);
            }
            writer.Write(data.Length);
            writer.Write(data);
        }
        return buffer.ToArray();
    }

    internal object[] Unpack(ReadOnlySpan<byte> key)
    {
        static ArgumentException Invalid() => new("Invalid tombstone key.");
        if (columns == null) return key.Length == 16 ? [new Guid(key)] : throw Invalid();
        if (key.Length < 4 || ReadInt32LittleEndian(key) != columns.Length) throw Invalid();
        key = key[4..];
        var values = new object[columns.Length];
        for (int i = 0; i < columns.Length; i++)
        {
            var column = columns[i];
            if (key.Length < 4) throw Invalid();
            int size = ReadInt32LittleEndian(key);
            key = key[4..];
            if ((uint)size > (uint)key.Length) throw Invalid();
            var data = key[..size];
            key = key[size..];
            values[i] = column.Code switch
            {
                CeType.Bit when size == 2 => ReadInt16LittleEndian(data) != 0,
                CeType.NChar or CeType.NVarChar when size % 2 == 0 => Encoding.Unicode.GetString(data),
                CeType.Binary or CeType.VarBinary => data.ToArray(),
                _ when size == column.Size && !column.Bit && !column.Variable => column.Decode(data, false),
                _ => throw Invalid()
            };
        }
        if (!key.IsEmpty) throw Invalid();
        return values;
    }
}
