using System.Collections;
using System.Data.SqlTypes;

namespace System.Data.SqlServerCe;

[Flags]
public enum ResultSetOptions
{
    None = 0, Updatable = 1, Scrollable = 2, Sensitive = 4, Insensitive = 8
}

[Flags]
public enum DbInsertOptions
{
    KeepCurrentPosition = 1, PositionOnInsertedRow = 2
}

internal enum CursorShape { Aggregate, Distinct, Schema, Union, ConstantUnion, SortedUnion }

internal sealed record SourceRow(long Id, byte[] Bytes);

internal sealed class RowBinding(int[] ordinals, Column[] columns, int generation = 0)
{
    internal object? Revision;
    internal Func<object[], bool>? Scan;
    internal readonly List<SourceRow> Rows = [];
    internal int[] Ordinals => ordinals;
    internal Func<object[], object>[]? Readers;
    internal RowBinding? Input;
    internal object[] Project(object[] row)
    {
        if (Readers == null) return ordinals.Select(i => row[i]).ToArray();
        var values = Input?.Project(row) ?? row;
        return Readers.Select(read => read(values)).ToArray();
    }
    internal Column[] Columns => columns;
    internal RowSlots Slots(Sdf db, string name)
    {
        var slots = db.Bookmarks(name);
        if (slots.Generation != generation) throw new DBConcurrencyException("Table was replaced.");
        return slots;
    }
}

public partial class SqlCeUpdatableRecord : IDataRecord
{
    internal readonly DataTable Table;
    readonly object?[] fields;
    readonly bool[] defaults;

    // A pending edit stores only assigned fields. A null assignment and
    // an untouched field have different meanings when Update is called.
    static readonly object Unchanged = new();
    static readonly object NullBuffer = new();
    internal bool Changed(int ordinal) => defaults[ordinal] || fields[ordinal] != Unchanged;

    internal SqlCeUpdatableRecord(DataTable table, bool pending = false)
    {
        Table = table;
        fields = new object?[table.Columns.Count];
        if (pending) Array.Fill(fields, Unchanged);
        defaults = new bool[fields.Length];
    }

    internal object Stored(int ordinal) => defaults[ordinal] || fields[ordinal] == NullBuffer ? DBNull.Value :
        fields[ordinal] is SqlDecimal number ? number : RecordValues.Unwrap(fields[ordinal]) ?? DBNull.Value;

    public void SetDefault(int ordinal) => defaults[ordinal] = true;
    public bool IsSetAsDefault(int ordinal) => defaults[ordinal];

    public void SetObjectRef(int ordinal, object value)
    {
        if (value == null) throw new NullReferenceException();
        if (value is not (byte[] or char[])) throw new ArgumentException("Expected a byte or character array.");
        fields[ordinal] = value;
        defaults[ordinal] = false;
    }

    public SqlChars GetSqlCharsRef(int ordinal) => (SqlChars)GetValue(ordinal);
    public SqlBytes GetSqlBytesRef(int ordinal) => (SqlBytes)GetValue(ordinal);

    public bool Updatable => true;
    public int FieldCount => Table.Columns.Count;
    public int HiddenFieldCount => 0;
    public object this[int ordinal] { get => GetValue(ordinal); set => SetValue(ordinal, value); }
    public object this[string name] { get => GetValue(GetOrdinal(name)); set => SetValue(GetOrdinal(name), value); }
    public object GetValue(int ordinal) => fields[ordinal] switch
    {
        SqlDecimal number => number.Value,
        var item when item == NullBuffer => null!,
        _ => fields[ordinal]!
    };
    internal bool Unset(int ordinal) => fields[ordinal] == null;
    void SetTyped(int ordinal, object value, CeType expected)
    {
        if (value == null) throw new NullReferenceException();
        var column = (Column)Table.Columns[ordinal].ExtendedProperties["Column"]!;
        if (column.Code != expected && !(expected switch
            {
                CeType.NVarChar => column.Code is CeType.NChar or CeType.NText,
                CeType.VarBinary => column.Code is CeType.Binary or CeType.Image,
                CeType.Numeric => column.Code == CeType.Money && value is decimal,
                _ => false
            }))
            throw new ArgumentException("The setter does not match the column type.");

        // Validate before touching the previous value or its DEFAULT marker.
        if (column.Code == CeType.Numeric && value is not SqlDecimal { IsNull: true })
        {
            var number = value is SqlDecimal sql ? sql : new SqlDecimal((decimal)value);
            var adjusted = SqlDecimal.ConvertToPrecScale(number, column.Precision, column.Scale);
            value = value is decimal ? (object)adjusted.Value : adjusted;
        }
        else if (column.Code == CeType.Money && value is decimal amount)
        {
            // Validate the currency range but keep the caller's scale until the write.
            _ = decimal.ToOACurrency(amount);
        }
        fields[ordinal] = value is SqlDecimal { IsNull: false } ? value : RecordValues.Unwrap(value);
        defaults[ordinal] = false;
    }

    public void SetValue(int ordinal, object? value)
    {
        if (value is char[]) throw new ArgumentException("Use SetObjectRef for character arrays.");
        if (value is SqlDecimal { IsNull: false } number &&
            Table.Columns[ordinal].ExtendedProperties["Column"] is Column { WideNumeric: true })
        {
            fields[ordinal] = number;
            defaults[ordinal] = false;
            return;
        }
        // Boxed SQL buffers represent an explicit null in CE, distinct from an unset field.
        object? converted = value is SqlChars { IsNull: false } or SqlBytes { IsNull: false }
            ? NullBuffer : RecordValues.Unwrap(value);
        Type type = GetFieldType(ordinal);
        if (value is not INullable && converted is not (null or DBNull) && !type.IsInstanceOfType(converted))
        {
            if (converted is Guid id && type == typeof(string)) converted = id.ToString();
            else if (type == typeof(Guid) && converted is string text) converted = Guid.Parse(text);
            else
            {
                try { converted = Convert.ChangeType(converted, type, Globalization.CultureInfo.CurrentCulture); }
                catch (InvalidCastException e) { throw new ArgumentException("Invalid field value.", e); }
            }
        }
        fields[ordinal] = converted;
        defaults[ordinal] = false;
    }

    public int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int n = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < n; i++) values[i] = GetValue(i);
        return n;
    }

    public int SetValues(object[] values)
    {
        int n = values.Length;
        if (n > FieldCount) throw new IndexOutOfRangeException();
        for (int i = 0; i < n; i++) SetValue(i, values[i]);
        return n;
    }

    public bool IsDBNull(int ordinal) => fields[ordinal] == NullBuffer || fields[ordinal] is null or DBNull or INullable { IsNull: true };
    public string GetName(int ordinal) => ((Column)Table.Columns[ordinal].ExtendedProperties["Column"]!).Name;
    public Type GetFieldType(int ordinal) => Table.Columns[ordinal].DataType == typeof(object)
        ? ((Column)Table.Columns[ordinal].ExtendedProperties["Column"]!).Type : Table.Columns[ordinal].DataType;
    public string GetDataTypeName(int ordinal) =>
        ((Column)Table.Columns[ordinal].ExtendedProperties["Column"]!).Code.ToString();
    public int GetOrdinal(string name) => SqlCeDataReader.FindOrdinal(Table.Columns, name);

    public IDataReader GetData(int ordinal) => throw new NotSupportedException();
    public long GetBytes(int ordinal, long dataIndex, byte[]? buffer, int bufferIndex, int length)
    {
        if (IsDBNull(ordinal)) throw new SqlNullValueException();
        return SqlCeDataReader.CopyField((byte[])RecordValues.Unwrap(GetValue(ordinal))!,
            dataIndex, buffer, bufferIndex, length);
    }

    public long GetChars(int ordinal, long dataIndex, char[]? buffer, int bufferIndex, int length)
    {
        if (IsDBNull(ordinal)) throw new SqlNullValueException();
        ReadOnlySpan<char> source = fields[ordinal] is char[] chars ? chars : GetString(ordinal).AsSpan();
        return SqlCeDataReader.CopyField(source, dataIndex, buffer, bufferIndex, length);
    }

    object RequiredValue(int ordinal) => IsDBNull(ordinal) ? throw new SqlNullValueException() : GetValue(ordinal);

    public bool GetBoolean(int ordinal) => (bool)RequiredValue(ordinal);
    public byte GetByte(int ordinal) => (byte)RequiredValue(ordinal);
    public short GetInt16(int ordinal) => (short)RequiredValue(ordinal);
    public int GetInt32(int ordinal) => (int)RequiredValue(ordinal);
    public long GetInt64(int ordinal) => (long)RequiredValue(ordinal);
    public float GetFloat(int ordinal) => (float)RequiredValue(ordinal);
    public double GetDouble(int ordinal) => (double)RequiredValue(ordinal);
    public decimal GetDecimal(int ordinal) => (decimal)RequiredValue(ordinal);
    public DateTime GetDateTime(int ordinal) => (DateTime)RequiredValue(ordinal);
    public Guid GetGuid(int ordinal) => (Guid)RequiredValue(ordinal);
    public string GetString(int ordinal) => (string)RecordValues.Unwrap(RequiredValue(ordinal))!;
    public char GetChar(int ordinal) => throw new NotSupportedException();

    public void SetBoolean(int ordinal, bool value) => SetTyped(ordinal, value, CeType.Bit);
    public void SetByte(int ordinal, byte value) => SetTyped(ordinal, value, CeType.TinyInt);
    public void SetInt16(int ordinal, short value) => SetTyped(ordinal, value, CeType.SmallInt);
    public void SetInt32(int ordinal, int value) => SetTyped(ordinal, value, CeType.Int);
    public void SetInt64(int ordinal, long value) => SetTyped(ordinal, value, CeType.BigInt);
    public void SetFloat(int ordinal, float value) => SetTyped(ordinal, value, CeType.Real);
    public void SetDouble(int ordinal, double value) => SetTyped(ordinal, value, CeType.Float);
    public void SetDecimal(int ordinal, decimal value) => SetTyped(ordinal, value, CeType.Numeric);
    public void SetDateTime(int ordinal, DateTime value) => SetTyped(ordinal, value, CeType.DateTime);
    public void SetGuid(int ordinal, Guid value) => SetTyped(ordinal, value, CeType.UniqueIdentifier);
    public void SetString(int ordinal, string value) => SetTyped(ordinal, value, CeType.NVarChar);
    public void SetChar(int ordinal, char value) => throw new NotSupportedException();
}

public partial class SqlCeResultSet : SqlCeDataReader
{
    SqlCeConnection connection;
    SqlCeTransaction? transaction;
    RowBinding binding;
    object? batchOwner;
    IndexCursor? Index => table.ExtendedProperties["Index"] as IndexCursor;
    int position = -1;
    Queue<object[]>? unionRows;
    SqlCeUpdatableRecord? edit;
    // Once the cursor opens its edit buffer, Update continues to issue a
    // write even after navigation has cleared all assigned fields.
    bool editInitialized;
    bool afterDelete;

    // Derived cursors can be constructed before ExecuteResultSet binds them.
    protected SqlCeResultSet() : base(new DataTable(), 0, null)
    {
        connection = null!;
        binding = new RowBinding([], []);
    }

    internal SqlCeResultSet(SqlCeCommand command, DataTable data, ResultSetOptions options)
        : base(data, -1, null) => Bind(command, data, options);

    internal void FlushBeforeReuse()
    {
        if (batchOwner != null) connection.FlushDeferred(batchOwner);
    }

    internal void Rebind(SqlCeCommand command, DataTable data, ResultSetOptions options)
    {
        Bind(command, data, options);
        edit = null;
        editInitialized = false;
        table = data;
        schemaTable = null;
        ResetReader();
    }

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(connection), nameof(binding))]
    void Bind(SqlCeCommand command, DataTable data, ResultSetOptions options)
    {
        bool scroll = options.HasFlag(ResultSetOptions.Scrollable);
        bool insensitive = options.HasFlag(ResultSetOptions.Insensitive);
        if (insensitive && command.CommandType == CommandType.TableDirect)
            throw new InvalidOperationException("Base Table cursors can never be insensitive.");
        if (data.ExtendedProperties["CursorShape"] is CursorShape shape)
        {
            // A forward-only DISTINCT projection of exactly one unique index
            // still identifies the base row. A keyset cursor cannot use it.
            bool needsRows = (options & (ResultSetOptions.Updatable | ResultSetOptions.Sensitive)) != 0;
            if (needsRows && scroll && data.ExtendedProperties["UnionTableFirst"] is bool tableFirst)
            {
                // Keyset projections add a bookmark column only on the table side.
                int count = data.Columns.Count;
                throw Statement.UnionWidthError(tableFirst ? count + 1 : count, tableFirst ? count : count + 1);
            }
            if (needsRows && (scroll || data.ExtendedProperties["Binding"] == null))
                throw CursorError(shape, options, scroll);
            insensitive |= scroll;
        }
        if (data.ExtendedProperties["ReadError"] is SqlCeException error) throw error;
        var rows = data.ExtendedProperties["UnionRows"] as List<object[]>;
        Queue<object[]>? pending = null;
        if (rows != null)
        {
            insensitive |= scroll;
            if (rows.Count != 0 && rows[0] is [SqlCeException failure]) throw failure;
            data.ExtendedProperties.Remove("UnionRows");
            if (insensitive && rows.Count != 0)
            {
                // CE opens an insensitive cursor by fetching its first row.
                pending = new Queue<object[]>(rows);
                AppendUnionRow(data, pending.Dequeue());
            }
        }
        recordsAffected = -1;
        binding = data.ExtendedProperties["Binding"] as RowBinding ??
            (options.HasFlag(ResultSetOptions.Updatable)
                ? throw new NotSupportedException("Updates require a single table projection.")
                : new RowBinding([], []));
        dynamicScan = command.CommandType == CommandType.TableDirect || !scroll && binding.Scan != null;
        if (!dynamicScan && options == ResultSetOptions.None) binding.Revision = null;
        connection = command.ExecutionConnection;
        transaction = command.EffectiveTransaction;
        batchOwner = null;
        if (transaction == null && AppContext.TryGetSwitch(
            "System.Data.SqlServerCe.Managed.BatchResultSetInserts", out bool batch) && batch)
            batchOwner = new object();
        sensitivity = insensitive
            ? ResultSetSensitivity.Insensitive : ResultSetSensitivity.Sensitive;
        updatable = options.HasFlag(ResultSetOptions.Updatable);
        scrollable = scroll;
        SetRangeRows(insensitive ? null : rows);
        unionRows = pending;
    }

    static void AppendUnionRow(DataTable data, object[] row)
    {
        if (row is [SqlCeException failure]) throw failure;
        for (int i = 0; i < row.Length; i++)
            if (row[i] is Statement.DeferredField field) row[i] = field.Read(materialize: true);
        data.Rows.Add(row);
    }

    // Keep successfully fetched rows for backward navigation. A conversion
    // failure consumes just that source row and invalidates the current values.
    void FetchUnionThrough(long target)
    {
        if (unionRows == null) return;
        try
        {
            while (table.Rows.Count <= target && unionRows.TryPeek(out var row))
            {
                if (row is [Statement.RepeatedReadError terminal]) throw terminal.Error;
                AppendUnionRow(table, unionRows.Dequeue());
            }
        }
        catch (SqlCeException)
        {
            invalidAbsolute = true;
            throw;
        }
        if (unionRows.Count == 0) unionRows = null;
    }

    static SqlCeException CursorError(CursorShape shape, ResultSetOptions options, bool scroll)
    {
        if (shape == CursorShape.Union)
        {
            var union = new SqlCeError(25609, -2147217900,
                $"Cannot generate an updatable cursor for the query because one or more tables are not explicitly joined together. [ Cursor Option = {(int)options} ]",
                ["", "", ""]);
            union.NumericErrorParameters[0] = (int)options;
            return new SqlCeException(union);
        }
        var (code, reason) = shape switch
        {
            CursorShape.SortedUnion when !scroll => (25602, "a SPOOL/SORT operator"),
            CursorShape.SortedUnion or CursorShape.ConstantUnion => (scroll ? 25599 : 25603, "a UNION operator"),
            CursorShape.Aggregate => (scroll ? 25596 : 25600, "an explicit or implicit GROUP BY operator"),
            CursorShape.Distinct => (scroll ? 25595 : 25586, "a DISTINCT operator"),
            _ => (25612, "no updatable column")
        };
        string kind = scroll && shape != CursorShape.Schema ? "a keyset" : "an updatable";
        var error = new SqlCeError(code, -2147217900,
            $"Cannot generate {kind} cursor for the query because there is {reason}. [ Cursor Option = {(int)options} ]",
            ["", "", ""]);
        error.NumericErrorParameters[0] = (int)options;
        return new SqlCeException(error);
    }

    bool updatable, scrollable;
    ResultSetSensitivity sensitivity;
    public bool Updatable => !IsClosed ? updatable : throw new InvalidOperationException("The cursor is closed.");
    public bool Scrollable => !IsClosed ? scrollable : throw new InvalidOperationException("The cursor is closed.");

    void EnsureWritable()
    {
        if (IsClosed || !Updatable) throw new InvalidOperationException("The result set is not writable.");
    }

    public ResultSetSensitivity Sensitivity => !IsClosed ? sensitivity : throw new InvalidOperationException("The cursor is closed.");

    protected override void OnMove() => base.OnMove();

    private protected override void OnReset()
    {
        position = -1;
        binaryReads = null;
        deletedKey = null;
        afterDelete = false;
    }
    private protected override void BeforeMove()
    {
        if (batchOwner != null) connection.FlushDeferred(batchOwner);
        edit = null;
        binaryReads = null;
    }
    private protected override void AfterRead(bool found)
    {
        afterDelete = false;
        position = found ? position + 1 : table.Rows.Count;
    }

    public override IEnumerator GetEnumerator() => new ResultSetEnumerator(this);

    internal SqlCeUpdatableRecord SnapshotRecord()
    {
        var record = new SqlCeUpdatableRecord(table);
        for (int i = 0; i < FieldCount; i++)
        {
            object value = RawValue(i);
            record.SetValue(i, value is byte[] bytes ? bytes.Clone() : value);
        }
        return record;
    }

    internal bool Move(int target, bool notify = true)
    {
        if (IsClosed) throw new InvalidOperationException();
        BeforeMove();
        bool hadRow = onRow;
        ResetReader();
        while (position < target && Advance()) { }
        if (notify && (hadRow || onRow)) OnMove();
        return onRow;
    }

    public bool ReadAbsolute(int position)
    {
        if (!Scrollable) throw new InvalidOperationException();
        RefreshRows();
        if (position < 0) FetchUnionThrough(int.MaxValue);
        else if (unionRows != null)
        {
            // Absolute positions count source rows, including failed fetches.
            int targetRow = position;
            while (unionRows != null && targetRow >= table.Rows.Count)
            {
                try { FetchUnionThrough(targetRow); }
                catch (SqlCeException e) when (e.NativeError is 26306 or 25901) { targetRow--; }
            }
            position = targetRow;
        }
        int target = position < 0 ? table.Rows.Count + position : position;
        if ((uint)target < (uint)table.Rows.Count) return Move(target);
        // CE clears the current values but keeps the navigation bookmark.
        BeforeMove();
        invalidAbsolute = true;
        return false;
    }

    public bool ReadFirst() => ReadAbsolute(0);
    public bool ReadLast() => ReadAbsolute(-1);
    public bool ReadRelative(int position)
    {
        if (!Scrollable) throw new InvalidOperationException();
        if (position == 0 && (afterDelete || Index != null) && !IsClosed)
        {
            BeforeMove();
            return !afterDelete && this.position >= 0 && this.position < table.Rows.Count;
        }
        int adjustment = position < 0 ? BackwardAdjustment : 0;
        try { RefreshRows(position); }
        catch (SqlCeException) when (unionRows != null)
        {
            Move(table.Rows.Count - 1, notify: false);
            invalidAbsolute = true;
            throw;
        }
        bool found = Move((int)Math.Clamp((long)this.position + position + adjustment, -1, table.Rows.Count), notify: false);
        if (position != 0) OnMove();
        return found;
    }
    // A direct scan backs up from the gap. A SQL keyset backs up from
    // the predecessor. Indexed scans already resume by their saved key.
    int BackwardAdjustment => afterDelete && dynamicScan && Index == null ? 1 : 0;

    public bool ReadPrevious()
    {
        if (!Scrollable) throw new InvalidOperationException();
        int adjustment = BackwardAdjustment;
        RefreshRows(-1);
        return Move(position - 1 + adjustment);
    }

    public SqlCeUpdatableRecord CreateRecord()
    {
        EnsureWritable();
        return new SqlCeUpdatableRecord(table);
    }

    SqlCeUpdatableRecord Edit()
    {
        EnsureWritable();
        if (!afterDelete && (invalidAbsolute || position < 0 || position >= table.Rows.Count)) throw new InvalidOperationException("No current row.");
        editInitialized = true;
        return edit ??= new SqlCeUpdatableRecord(table, pending: true);
    }

    public void SetValue(int ordinal, object? value)
    {
        var row = Edit();
        if (value != null || row.Changed(ordinal)) row.SetValue(ordinal, value);
    }
    public void SetObjectRef(int ordinal, object buffer) => Edit().SetObjectRef(ordinal, buffer);
    public void SetDefault(int ordinal) => Edit().SetDefault(ordinal);
    public bool IsSetAsDefault(int ordinal)
    {
        EnsureWritable();
        editInitialized = true;
        if ((uint)ordinal >= (uint)FieldCount) throw new IndexOutOfRangeException();
        return edit?.IsSetAsDefault(ordinal) ?? false;
    }

    public int SetValues(object[] values)
    {
        int n = values.Length;
        if (n > FieldCount) throw new IndexOutOfRangeException();
        for (int i = 0; i < n; i++) SetValue(i, values[i]);
        return n;
    }

    public void SetBoolean(int ordinal, bool value) => Edit().SetBoolean(ordinal, value);
    public void SetByte(int ordinal, byte value) => Edit().SetByte(ordinal, value);
    public void SetInt16(int ordinal, short value) => Edit().SetInt16(ordinal, value);
    public void SetInt32(int ordinal, int value) => Edit().SetInt32(ordinal, value);
    public void SetInt64(int ordinal, long value) => Edit().SetInt64(ordinal, value);
    public void SetFloat(int ordinal, float value) => Edit().SetFloat(ordinal, value);
    public void SetDouble(int ordinal, double value) => Edit().SetDouble(ordinal, value);
    public void SetDecimal(int ordinal, decimal value) => Edit().SetDecimal(ordinal, value);
    public void SetDateTime(int ordinal, DateTime value) => Edit().SetDateTime(ordinal, value);
    public void SetGuid(int ordinal, Guid value) => Edit().SetGuid(ordinal, value);
    public void SetString(int ordinal, string value) => Edit().SetString(ordinal, value);
    public void SetChar(int ordinal, char c) => throw new NotSupportedException();

    public void Insert(SqlCeUpdatableRecord record) => Insert(record, DbInsertOptions.KeepCurrentPosition);

    public void Insert(SqlCeUpdatableRecord record, DbInsertOptions options)
    {
        lock (connection.TransactionGate) InsertRow(record, options);
    }

    void InsertRow(SqlCeUpdatableRecord record, DbInsertOptions options)
    {
        EnsureWritable();
        const DbInsertOptions both = DbInsertOptions.KeepCurrentPosition | DbInsertOptions.PositionOnInsertedRow;
        if (record.Table != table || (options & both) == both)
            throw new ArgumentException("Invalid insert record or option.");
        if (options == DbInsertOptions.PositionOnInsertedRow && !Scrollable && !tableDirect)
            throw new SqlCeException(new SqlCeError(25593, -2147467259,
                "Bookmark is not supported for this cursor.", ["", "", ""]));
        using var write = connection.BeginWrite(transaction, table.TableName, batchOwner, insert: true);
        var db = connection.ForInsert(transaction, batchOwner);
        bool batch = transaction != null || batchOwner != null;
        var heap = Target(db, batch, insert: true);
        var values = new object[heap.Columns.Length];
        CopyFields(record, values);
        for (int i = 0; i < values.Length; i++) values[i] ??= Statement.DefaultValue(heap.Columns[i]);
        for (int i = 0; i < values.Length; i++)
            if (heap.Columns[i].Identity != null && values[i] is not DBNull)
                throw Identity.ReadOnly(heap.Columns[i], false);
        using var reservation = connection.GenerateIdentity(db, heap, values);
        using var allocations = batch ? heap.LongValues?.BeginInsert() : null;
        db.Stamp(heap, values, true);
        var bytes = heap.Encode(values);
        var stored = heap.Decode(bytes);
        object[] projected = binding.Project(stored);
        int target = Index?.InsertionPoint(table, projected) ?? table.Rows.Count;
        bool select = options == DbInsertOptions.PositionOnInsertedRow;
        if (target < 0 && select)
            throw new SqlCeException(new SqlCeError(25001, -2147467259,
                "Either the cursor is not on a row or there are no rows left.", ["", "", ""]));
        int ordinal = connection.Insert(db, heap, bytes, stored);
        reservation?.Accept();
        allocations?.Accept();
        if (target < 0) return;
        var row = table.NewRow();
        row.ItemArray = projected;
        binding.Rows.Insert(target, new(db.Bookmarks(table.TableName).Id(ordinal), bytes));
        table.Rows.InsertAt(row, target);
        if (select) Move(target);
        else if (position >= target)
        {
            var pending = edit;
            Move(position + 1);
            edit = pending;
        }
    }

    Heap Target(Sdf db, bool batch = false, bool insert = false)
    {
        binding.Slots(db, table.TableName);
        var heap = batch ? db.InsertTable(table.TableName) : db.Table(table.TableName, true, pointWrite: insert);
        if (!heap.Columns.SequenceEqual(binding.Columns)) throw new DBConcurrencyException("Table schema changed.");
        return heap;
    }

    object[] Project(Heap heap, byte[] bytes)
    {
        var stored = heap.Decode(bytes);
        return binding.Project(stored);
    }

    void CopyFields(SqlCeUpdatableRecord row, object[] values, bool boundView = false)
    {
        for (int i = 0; i < FieldCount; i++)
        {
            if (!row.Changed(i)) continue;
            int ordinal = binding.Ordinals[i];
            bool useDefault = row.IsSetAsDefault(i);
            if (row.Unset(i) && !useDefault && row != edit) continue;
            if (ordinal < 0)
            {
                if (boundView && Equals(row.Stored(i), table.Rows[position][i])) continue;
                throw NotUpdatable(i);
            }
            var column = binding.Columns[ordinal];
            if (column.Identity != null || column.Code == CeType.RowVersion || column.SystemColumn)
            {
                if (boundView && !useDefault &&
                    StructuralComparisons.StructuralEqualityComparer.Equals(row.Stored(i), values[ordinal])) continue;
                if (tableDirect && column.Code == CeType.RowVersion && !useDefault && row.Stored(i) is DBNull) continue;
                throw tableDirect ? Identity.ReadOnly(column, false) : NotUpdatable(i);
            }
            values[ordinal] = useDefault ? Statement.DefaultValue(column) : row.Stored(i);
        }
    }

    SqlCeException NotUpdatable(int ordinal)
    {
        string name = table.Columns[ordinal].Caption;
        return new SqlCeException(new SqlCeError(25588, -2147467259,
            $"Column is not updatable. [ Name of column = {name} ]", [name, "", ""]));
    }

    public void Update() => SaveRow(false);
    public void Delete() => SaveRow(true);

    void SaveRow(bool delete, bool checkOriginal = false)
    {
        lock (connection.TransactionGate) SaveCurrentRow(delete, checkOriginal);
    }

    void SaveCurrentRow(bool delete, bool checkOriginal)
    {
        EnsureWritable();
        if (invalidAbsolute || position < 0 || position >= binding.Rows.Count) throw new InvalidOperationException("No current row.");
        if (!delete && edit == null && !editInitialized) return;
        var source = binding.Rows[position];
        using var write = connection.BeginWrite(transaction, table.TableName, delete: delete);
        var db = connection.Snapshot(transaction, true);
        var heap = Target(db);
        int index = db.Bookmarks(table.TableName).Find(source.Id, heap.Rows.Count);
        // Bound views submit a complete snapshot and require optimistic
        // concurrency. A live result set submits only explicitly edited fields.
        if (checkOriginal && (index < 0 || !source.Bytes.AsSpan().SequenceEqual(heap.Rows[index])))
            throw new DBConcurrencyException("The selected record changed.");
        if (index < 0) throw DeletedRow();
        if (delete) db.DeleteRows(heap, [index]);
        else
        {
            var values = heap.Decode(heap.Rows[index]);
            var before = heap.LongValues == null ? null : (object[])values.Clone();
            if (edit != null) CopyFields(edit, values, checkOriginal);
            db.Stamp(heap, values, false);
            db.ReplaceRow(heap, index, heap.Encode(values, heap.Rows[index], before));
        }
        object[]? projected = delete ? null : Project(heap, heap.Rows[index]);
        // A table cursor keeps its original index position until navigation.
        // Cache that key before exposing the new field values to getters.
        byte[]? original = Index?.Stored(table.Rows[position]);
        db.Save(heap, delete, updating: !delete);
        connection.Apply(db);
        if (delete)
        {
            BeforeMove();
            binding.Rows.RemoveAt(position);
            table.Rows.RemoveAt(position);
            if (original == null) Move(position - 1, notify: false);
            else
            {
                ResetReader();
                deletedKey = (original, source.Id);
            }
            // The navigation bookmark must never become a write target.
            afterDelete = invalidAbsolute = true;
            onRow = false;
        }
        else
        {
            // Explicit assignments remain visible and are replayed on another
            // Update until the cursor moves. Refresh only the underlying row.
            binaryReads = null;
            table.Rows[position].ItemArray = projected!;
            binding.Rows[position] = new(source.Id, heap.Rows[index]);
        }
    }
}
