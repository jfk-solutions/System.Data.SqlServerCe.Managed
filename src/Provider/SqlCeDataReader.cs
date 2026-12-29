using System.Collections;
using System.Globalization;
using System.Data.SqlTypes;
using System.Data.Common;

namespace System.Data.SqlServerCe;

public sealed class SqlCeType
{
    readonly CeType code;
    internal SqlCeType(CeType code) => this.code = code;
    public SqlDbType SqlDbType => code == CeType.RowVersion ? SqlDbType.Timestamp : code == CeType.Numeric ? SqlDbType.Decimal : Enum.Parse<SqlDbType>(code.ToString());
    public override string ToString() => code.ToString();
}

public class SqlCeDataReader : DbDataReader
{
    private protected DataTableReader reader;
    readonly SqlCeConnection? close;
    readonly CommandBehavior behavior;
    SqlCeConnection? session;

    SqlCeCommand? command;
    private protected bool tableDirect;
    string? scanTable;
    int rowsUntilEscalation;
    internal bool ClosesConnection => close != null;

    internal void Attach(SqlCeConnection owner, SqlCeCommand source)
    {
        tableDirect = source.CommandType == CommandType.TableDirect;
        if (source.EffectiveTransaction?.IsolationLevel == IsolationLevel.RepeatableRead &&
            table.ExtendedProperties["ScanLock"] is ValueTuple<string, int> escalation)
            (scanTable, rowsUntilEscalation) = escalation;
        if (session == owner && command == source) return;
        command?.Cursors.Remove(this);
        source.Cursors.Add(this, source);
        command = source;
        session?.Cursors.Remove(this);
        owner.Cursors.Add(this, owner);
        session = owner;
    }

    Sdf.IndexReader? stream;
    Sdf.HeapReader? scan;
    IEnumerator<object[]>? forwardRange;
    List<object[]>? rangeRows;
    readonly SqlCeException? readError;
    int rangeIndex;
    private protected void SetRangeRows(List<object[]>? rows)
    {
        rangeRows = rows;
        rangeIndex = 0;
        streamed = null;
    }
    private protected DataTable table;
    internal SqlCeDataReader(DataTable table, int affected, SqlCeConnection? close, CommandBehavior behavior = CommandBehavior.Default)
    {
        this.table = table;
        readError = table.ExtendedProperties["ReadError"] as SqlCeException;
        rangeRows = table.ExtendedProperties["RangeRows"] as List<object[]>;
        if (rangeRows != null) table.ExtendedProperties.Remove("RangeRows");
        forwardRange = table.ExtendedProperties["ForwardRange"] as IEnumerator<object[]>;
        if (forwardRange != null) table.ExtendedProperties.Remove("ForwardRange");
        scan = table.ExtendedProperties["HeapReader"] as Sdf.HeapReader;
        if (scan != null) table.ExtendedProperties.Remove("HeapReader");
        stream = table.ExtendedProperties["IndexReader"] as Sdf.IndexReader;
        if (stream != null) table.ExtendedProperties.Remove("IndexReader");
        reader = table.CreateDataReader();
        recordsAffected = affected;
        this.behavior = behavior;
        this.close = close;
    }

    public new void Dispose() => base.Dispose();
    protected override void Dispose(bool disposing) => base.Dispose(disposing);
    protected bool IsCommandBehavior(CommandBehavior condition) => (behavior & condition) == condition;
    protected virtual void OnMove() { }
    public int HiddenFieldCount => 0;

    private protected int recordsAffected;
    public override int RecordsAffected => recordsAffected;
    public override int Depth => 0;
    public override int FieldCount => reader.FieldCount;
    public override bool HasRows
    {
        get
        {
            if (IsClosed) throw new InvalidOperationException("The reader is closed.");
            if (!tableDirect && this is not SqlCeResultSet { Scrollable: true })
                throw new InvalidOperationException("SQL Server Compact does not support calls to HasRows property if the underlying cursor is not scrollable.");

            // CE probes the cursor and returns to the position before row one.
            BeforeMove();
            RefreshRows();
            ResetReader();
            if (stream != null)
            {
                lock (stream.Gate)
                {
                    stream = stream.Refresh(seeking: true);
                    stream.Rewind();
                    return stream.HasRows;
                }
            }
            scan?.Rewind();
            return scan?.HasRows ?? reader.HasRows;
        }
    }
    public override bool IsClosed => reader.IsClosed;
    object[]? streamed;
    private protected bool onRow, invalidAbsolute;
    private protected static SqlCeException DeletedRow() =>
        new(new SqlCeError(0, -2147217885, "The current row was deleted.", ["", "", ""]));

    DataTableReader Current
    {
        get
        {
            if (stream?.Deleted == true)
                throw DeletedRow();
            if (!onRow || invalidAbsolute) throw new InvalidOperationException("No data exists for the row/column.");
            return reader;
        }
    }

    public override object this[int index] => GetValue(index);
    public override object this[string name] => GetValue(GetOrdinal(name));
    int pendingSeek = -1;
    public bool Seek(DbSeekOptions dbSeekOptions, params object[] index)
    {
        if (IsClosed) throw new InvalidOperationException();
        if (stream != null)
        {
            lock (stream.Gate)
            {
                var current = stream.Refresh(seeking: true);
                if (!current.Seek(dbSeekOptions, index)) return false;
                stream = current;
            }
            ResetReader();
            return true;
        }
        var cursor = table.ExtendedProperties["Index"] as IndexCursor ?? throw IndexCursor.MissingIndex();
        // A failed seek must preserve both the current record and the old
        // navigation position, even when a refresh would move or hide it.
        int? refreshed = null;
        RefreshRows(accept: keys =>
        {
            int found = cursor.Find(keys, dbSeekOptions, index);
            refreshed = found >= 0 && found < keys.Count ? found : -1;
            return refreshed >= 0;
        });
        int target = refreshed ?? cursor.Find(cursor.Keys(table), dbSeekOptions, index);
        if (target < 0 || target >= table.Rows.Count) return false;
        BeforeMove();
        ResetReader();
        pendingSeek = target;
        return true;
    }

    private protected void ResetReader()
    {
        reader.Close();
        reader = table.CreateDataReader();
        pendingSeek = -1;
        streamed = null;
        onRow = invalidAbsolute = false;
        OnReset();
    }

    private protected virtual void OnReset() { }
    private protected virtual void RefreshRows(int direction = 0, Func<IndexKeys, bool>? accept = null) { }
    private protected virtual void BeforeMove() { }
    private protected virtual void AfterRead(bool found) { }

    public override bool Read()
    {
        if (IsClosed) throw new InvalidOperationException("The reader is closed.");
        if (readError != null) throw readError;
        // SingleRow stops before moving off the returned record.
        if (IsCommandBehavior(CommandBehavior.SingleRow) && (streamed != null || onRow)) return false;
        BeforeMove();
        if (scan != null || stream != null || rangeRows != null || forwardRange != null)
        {
            streamed = null;
            if (rangeRows != null)
            {
                if (rangeIndex < rangeRows.Count)
                {
                    var row = rangeRows[rangeIndex];
                    if (row is [Statement.RepeatedReadError terminal]) throw terminal.Error;
                    rangeIndex++;
                    if (row is [SqlCeException failure]) throw failure;
                    streamed = row;
                }
            }
            else if (scan != null) streamed = scan.Read();
            else if (forwardRange != null)
            {
                if (forwardRange.MoveNext()) streamed = forwardRange.Current;
            }
            else
            {
                lock (stream!.Gate)
                {
                    stream = stream.Refresh(seeking: false);
                    streamed = stream.Read();
                }
                if (stream.Deleted) return true;
            }
            if (streamed != null)
            {
                RecordScanFetch();
                return true;
            }
            reader.Read();
            return false;
        }
        if (pendingSeek < 0) RefreshRows(1);
        bool hadRow = onRow;
        bool found = Advance();
        if (found) RecordScanFetch();
        if (found || hadRow) OnMove();
        return found;
    }

    void RecordScanFetch()
    {
        if (rowsUntilEscalation > 0 && --rowsUntilEscalation == 0)
            session?.PromoteScan(scanTable!);
    }

    private protected bool Advance()
    {
        if (pendingSeek >= 0)
        {
            for (int i = 0; i < pendingSeek; i++) AfterRead(reader.Read());
            pendingSeek = -1;
        }
        invalidAbsolute = false;
        bool found = onRow = reader.Read();
        AfterRead(found);
        return found;
    }
    // CE supports one result per command. Probing for another preserves
    // both the current row and the remaining records.
    public override bool NextResult() => false;

    public override void Close()
    {
        if (reader.IsClosed) return;
        BeforeMove();
        CloseFromConnection();
        close?.Close();
    }

    // The session flushes deferred writes itself when closing. Do not recurse
    // through CommandBehavior.CloseConnection while tearing down its cursors.
    internal void CloseFromConnection()
    {
        streamed = null;
        rangeRows = null;
        forwardRange?.Dispose();
        forwardRange = null;
        scan?.Dispose();
        scan = null;
        stream = null;
        reader.Close();
        session?.Cursors.Remove(this);
        session = null;
        command?.Cursors.Remove(this);
        command = null;
    }
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, false);
    void CheckMetadata()
    {
        if (IsClosed || table.Columns.Count == 0) throw new InvalidOperationException("No column metadata is available.");
    }

    Column Metadata(int ordinal)
    {
        CheckMetadata();
        return (Column)table.Columns[ordinal].ExtendedProperties["Column"]!;
    }

    private protected DataTable? schemaTable;

    public override DataTable GetSchemaTable()
    {
        if (IsClosed) throw new InvalidOperationException();
        if (FieldCount == 0) return null!;
        if (schemaTable != null) return schemaTable;
        var schema = new DataTable("SchemaTable") { Locale = System.Globalization.CultureInfo.InvariantCulture };
        schema.Columns.Add("ColumnName", typeof(string));
        schema.Columns.Add("ColumnOrdinal", typeof(int));
        schema.Columns.Add("ColumnSize", typeof(int));
        schema.Columns.Add("NumericPrecision", typeof(short));
        schema.Columns.Add("NumericScale", typeof(short));
        schema.Columns.Add("IsUnique", typeof(bool));
        schema.Columns.Add("IsKey", typeof(bool));
        schema.Columns.Add("BaseColumnName", typeof(string));
        schema.Columns.Add("BaseTableName", typeof(string));
        schema.Columns.Add("DataType", typeof(Type));
        schema.Columns.Add("AllowDBNull", typeof(bool));
        schema.Columns.Add("ProviderType", typeof(SqlCeType));
        foreach (var key in new[] { "IsAliased", "IsExpression", "IsIdentity", "IsAutoIncrement",
                     "IsRowVersion", "IsLong", "IsReadOnly" })
            schema.Columns.Add(key, typeof(bool));
        bool hasKey = false;
        int firstUnique = -1;
        string? source = null;
        bool multipleTables = false;
        foreach (DataColumn column in table.Columns)
        {
            if (column.ExtendedProperties["Origin"] is not ColumnOrigin origin) continue;
            source ??= origin.Table;
            if (!source.Equals(origin.Table, StringComparison.OrdinalIgnoreCase)) multipleTables = true;
        }
        for (int i = 0; i < FieldCount; i++)
        {
            var c = Metadata(i);
            int size = c.Code switch
            {
                CeType.NChar or CeType.NVarChar => c.Size / 2,
                CeType.Image => 1073741823,
                CeType.NText => 536870911,
                _ => c.Size
            };
            object precision = c.Code switch { CeType.Numeric => c.Precision, CeType.Money => 19, _ => DBNull.Value };
            object scale = c.Code switch { CeType.Numeric => c.Scale, CeType.Money => 4, _ => DBNull.Value };
            string label = GetName(i);
            var properties = table.Columns[i].ExtendedProperties;
            hasKey |= properties["IsKey"] is true;
            if (firstUnique < 0 && properties["IsUnique"] is true) firstUnique = i;
            var origin = properties["Origin"] as ColumnOrigin;
            var field = origin?.Column ?? c;
            bool expression = properties["Expression"] is true || origin == null && table.TableName.Length == 0;
            bool identity = field.Identity != null && !multipleTables;
            schema.Rows.Add(label, i, size, precision, scale, properties["IsUnique"] ?? DBNull.Value,
                properties["IsKey"] ?? DBNull.Value, field.Name, expression ? "" : origin?.Table ?? table.TableName,
                c.Type, field.Nullable, new SqlCeType(c.Code), label != field.Name, expression, identity,
                identity, c.Code == CeType.RowVersion, c.Long,
                multipleTables || expression || c.Code == CeType.RowVersion || identity || field.SystemColumn);
        }
        schema.AcceptChanges();
        // CE promotes only the first projected unique field. Its original
        // IsKey remains false in the schema row's original version.
        if (!hasKey && firstUnique >= 0) schema.Rows[firstUnique]["IsKey"] = true;
        foreach (DataColumn column in schema.Columns) column.ReadOnly = true;
        return schemaTable = schema;
    }

    public override Type GetProviderSpecificFieldType(int ordinal) => Metadata(ordinal).Code switch
    {
        CeType.TinyInt => typeof(SqlByte),
        CeType.SmallInt => typeof(SqlInt16),
        CeType.Int => typeof(SqlInt32),
        CeType.BigInt => typeof(SqlInt64),
        CeType.Real => typeof(SqlSingle),
        CeType.Float => typeof(SqlDouble),
        CeType.Money => typeof(SqlMoney),
        CeType.Numeric => typeof(SqlDecimal),
        CeType.DateTime => typeof(SqlDateTime),
        CeType.Bit => typeof(SqlBoolean),
        CeType.UniqueIdentifier => typeof(SqlGuid),
        CeType.NChar or CeType.NVarChar or CeType.NText => typeof(SqlString),
        CeType.RowVersion or CeType.Binary or CeType.VarBinary or CeType.Image => typeof(SqlBinary),
        _ => throw new NotSupportedException()
    };

    public virtual SqlByte GetSqlByte(int ordinal) => IsDBNull(ordinal) ? SqlByte.Null : new SqlByte(GetByte(ordinal));
    public virtual SqlInt16 GetSqlInt16(int ordinal) => IsDBNull(ordinal) ? SqlInt16.Null : new SqlInt16(GetInt16(ordinal));
    public virtual SqlInt32 GetSqlInt32(int ordinal) => IsDBNull(ordinal) ? SqlInt32.Null : new SqlInt32(GetInt32(ordinal));
    public virtual SqlInt64 GetSqlInt64(int ordinal) => IsDBNull(ordinal) ? SqlInt64.Null : new SqlInt64(GetInt64(ordinal));
    public virtual SqlSingle GetSqlSingle(int ordinal) => IsDBNull(ordinal) ? SqlSingle.Null : new SqlSingle(GetFloat(ordinal));
    public virtual SqlDouble GetSqlDouble(int ordinal) => IsDBNull(ordinal) ? SqlDouble.Null : new SqlDouble(GetDouble(ordinal));
    public virtual SqlMoney GetSqlMoney(int ordinal) => IsDBNull(ordinal) ? SqlMoney.Null : new SqlMoney(GetDecimal(ordinal));
    public virtual SqlDecimal GetSqlDecimal(int ordinal) => RawValue(ordinal) switch
    {
        SqlDecimal number => number,
        DBNull => SqlDecimal.Null,
        decimal number => Metadata(ordinal) is { Code: CeType.Numeric, Precision: > 0 } column
            ? SqlDecimal.ConvertToPrecScale(new SqlDecimal(number), column.Precision, column.Scale)
            : new SqlDecimal(number),
        _ => throw new InvalidCastException()
    };
    public virtual SqlDateTime GetSqlDateTime(int ordinal) => IsDBNull(ordinal) ? SqlDateTime.Null : new SqlDateTime(GetDateTime(ordinal));
    public virtual SqlBoolean GetSqlBoolean(int ordinal) => IsDBNull(ordinal) ? SqlBoolean.Null : new SqlBoolean(GetBoolean(ordinal));
    public virtual SqlGuid GetSqlGuid(int ordinal) => IsDBNull(ordinal) ? SqlGuid.Null : new SqlGuid(GetGuid(ordinal));
    public virtual SqlString GetSqlString(int ordinal) => IsDBNull(ordinal) ? SqlString.Null : new SqlString(GetString(ordinal));
    public virtual SqlBinary GetSqlBinary(int ordinal) => IsDBNull(ordinal) ? SqlBinary.Null : new SqlBinary((byte[])GetValue(ordinal));

    public override int GetOrdinal(string name)
    {
        CheckMetadata();
        return FindOrdinal(table.Columns, name);
    }

    internal static int FindOrdinal(DataColumnCollection columns, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        // Repeated labels have synthetic DataTable keys. Resolve the visible
        // captions in CE order, retaining the indexed path for exact names.
        int index = columns.IndexOf(name);
        if (index >= 0 && columns[index].Caption == name) return index;
        int insensitive = -1, folded = -1;
        var comparer = CultureInfo.InvariantCulture.CompareInfo;
        const CompareOptions relaxed = CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;
        for (int i = 0; i < columns.Count; i++)
        {
            string label = columns[i].Caption;
            if (label == name) return i;
            if (insensitive < 0 && comparer.Compare(label, name, CompareOptions.IgnoreCase) == 0) insensitive = i;
            if (folded < 0 && comparer.Compare(label, name, relaxed) == 0) folded = i;
        }
        if (insensitive >= 0) return insensitive;
        return folded >= 0 ? folded : throw new IndexOutOfRangeException(name);
    }
    public override int GetValues(object[] values)
    {
        if (streamed == null)
        {
            int copied = Current.GetValues(values);
            for (int i = 0; i < copied; i++) values[i] = ClrValue(values[i]);
            return copied;
        }
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, streamed.Length);
        for (int i = 0; i < count; i++) values[i] = GetValue(i);
        return count;
    }
    public override long GetBytes(int ordinal, long dataIndex, byte[]? buffer, int bufferIndex, int length)
    {
        if (streamed?[ordinal] is Sdf.LargeValues.Field { IsText: false } field)
        {
            int count = CopyCount(field.Length, dataIndex, buffer, bufferIndex, length);
            if (buffer != null && count > 0) field.CopyBytes((int)dataIndex, buffer.AsSpan(bufferIndex, count));
            return count;
        }
        if (IsDBNull(ordinal)) throw new SqlNullValueException();
        return CopyField((byte[])GetValue(ordinal), dataIndex, buffer, bufferIndex, length);
    }

    public override long GetChars(int ordinal, long dataIndex, char[]? buffer, int bufferIndex, int length)
    {
        if (streamed?[ordinal] is Sdf.LargeValues.Field { IsText: true } field)
        {
            int count = CopyCount(field.Length, dataIndex, buffer, bufferIndex, length);
            if (buffer != null && count > 0) field.CopyChars((int)dataIndex, buffer.AsSpan(bufferIndex, count));
            return count;
        }
        if (IsDBNull(ordinal)) throw new SqlNullValueException();
        return CopyField(GetString(ordinal).AsSpan(), dataIndex, buffer, bufferIndex, length);
    }

    internal static long CopyField<T>(ReadOnlySpan<T> source, long offset, T[]? buffer, int index, int length)
    {
        int count = CopyCount(source.Length, offset, buffer, index, length);
        if (buffer != null && count > 0) source.Slice((int)offset, count).CopyTo(buffer.AsSpan(index));
        return count;
    }

    static int CopyCount<T>(int size, long offset, T[]? buffer, int index, int length)
    {
        if (buffer == null) return size;
        if (offset > size) return 0;
        if (offset < 0)
            throw new ArgumentOutOfRangeException($"Invalid source buffer (size of {buffer.Length}) offset: {offset}");
        if ((uint)index >= buffer.Length)
            throw new ArgumentOutOfRangeException($"Invalid destination buffer (size of {buffer.Length}) offset: {index}");
        if (length < 0) throw new IndexOutOfRangeException();
        int remaining = size - (int)offset;
        int count = Math.Min(remaining, length);
        if (count > buffer.Length - index)
        {
            string units = typeof(T) == typeof(char) ? "characters" : "bytes";
            throw new ArgumentOutOfRangeException($"The number of {units} available to read ({remaining}) " +
                $"is greater than the number of {units} left in the destination buffer ({buffer.Length - index}). " +
                $"The number of {units} requested to read was too large.");
        }
        return count;
    }

    public override bool IsDBNull(int ordinal) => streamed == null ? Current.IsDBNull(ordinal) :
        streamed[ordinal] is not Sdf.LargeValues.Field && StreamValue(ordinal) is DBNull;
    object StreamValue(int ordinal)
    {
        var value = streamed![ordinal];
        if (value is Statement.DeferredField field) streamed[ordinal] = value = field.Read();
        return value;
    }
    private protected object RawValue(int ordinal)
    {
        if (streamed == null) return Current.GetValue(ordinal);
        var value = StreamValue(ordinal);
        return value is int[] integers ? integers[ordinal] : value;
    }
    internal static object ClrValue(object value) => value is SqlDecimal number ? number.Value : value;
    public override object GetValue(int ordinal) => ClrValue(RawValue(ordinal));
    public override string GetName(int index)
    {
        CheckMetadata();
        string name = reader.GetName(index);
        return name.StartsWith('\0') ? table.Columns[index].Caption : name;
    }
    public override Type GetFieldType(int ordinal)
    {
        CheckMetadata();
        var type = reader.GetFieldType(ordinal);
        return type == typeof(object) ? Metadata(ordinal).Type : type;
    }
    public override string GetDataTypeName(int index) => Metadata(index).Code.ToString();

    // Check SQL NULL before casting, even when the requested type differs from the column.
    object RequiredValue(int ordinal)
    {
        object value = streamed == null ? Current.GetValue(ordinal) : StreamValue(ordinal);
        return value is DBNull ? throw new SqlNullValueException() : value;
    }

    public override bool GetBoolean(int ordinal) => (bool)RequiredValue(ordinal);
    public override byte GetByte(int ordinal) => (byte)RequiredValue(ordinal);
    public override char GetChar(int ordinal) => throw new NotSupportedException();
    public override DateTime GetDateTime(int ordinal) => (DateTime)RequiredValue(ordinal);
    public override decimal GetDecimal(int ordinal) => (decimal)ClrValue(RequiredValue(ordinal));
    public override double GetDouble(int ordinal) => (double)RequiredValue(ordinal);
    public override float GetFloat(int ordinal) => (float)RequiredValue(ordinal);
    public override Guid GetGuid(int ordinal) => (Guid)RequiredValue(ordinal);
    public override short GetInt16(int ordinal) => (short)RequiredValue(ordinal);
    public override int GetInt32(int ordinal)
    {
        var value = RequiredValue(ordinal);
        return value is int[] integers ? integers[ordinal] : (int)value;
    }
    public override long GetInt64(int ordinal) => (long)RequiredValue(ordinal);
    public override string GetString(int ordinal) => (string)RequiredValue(ordinal);
}
