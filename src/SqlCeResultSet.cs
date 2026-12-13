namespace System.Data.SqlServerCe;

[Flags]
public enum ResultSetOptions
{
    None = 0, Updatable = 1, Scrollable = 2, Sensitive = 4, Insensitive = 8
}

public enum DbInsertOptions
{
    KeepCurrentPosition = 1, PositionOnInsertedRow = 2
}

internal sealed record SourceRow(int Index, byte[] Bytes);

internal sealed class RowBinding(int[] ordinals, Column[] columns)
{
    internal readonly List<SourceRow> Rows = [];
    internal int[] Ordinals => ordinals;
    internal Column[] Columns => columns;
}

public class SqlCeUpdatableRecord : IDataRecord
{
    internal readonly DataRow Row;
    internal SqlCeUpdatableRecord(DataTable table) => Row = table.NewRow();

    public bool Updatable => true;
    public int FieldCount => Row.Table.Columns.Count;
    public int HiddenFieldCount => 0;
    public object this[int ordinal] { get => GetValue(ordinal); set => SetValue(ordinal, value); }
    public object this[string name] { get => Row[name]; set => SetValue(GetOrdinal(name), value); }
    public object GetValue(int ordinal) => Row[ordinal];
    public void SetValue(int ordinal, object? value) => Row[ordinal] = value ?? DBNull.Value;
    public int GetValues(object[] values)
    {
        int n = Math.Min(values.Length, FieldCount);
        Array.Copy(Row.ItemArray, values, n);
        return n;
    }

    public int SetValues(params object[] values)
    {
        int n = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < n; i++) SetValue(i, values[i]);
        return n;
    }

    public bool IsDBNull(int ordinal) => Row.IsNull(ordinal);
    public string GetName(int ordinal) => Row.Table.Columns[ordinal].ColumnName;
    public Type GetFieldType(int ordinal) => Row.Table.Columns[ordinal].DataType;
    public string GetDataTypeName(int ordinal) =>
        ((Column)Row.Table.Columns[ordinal].ExtendedProperties["Column"]!).Code.ToString();
    public int GetOrdinal(string name)
    {
        int i = Row.Table.Columns.IndexOf(name);
        return i < 0 ? throw new IndexOutOfRangeException(name) : i;
    }

    public IDataReader GetData(int ordinal) => throw new NotSupportedException();
    public long GetBytes(int ordinal, long offset, byte[]? buffer, int index, int length) =>
        Copy((byte[])Row[ordinal], offset, buffer, index, length);
    public long GetChars(int ordinal, long offset, char[]? buffer, int index, int length) =>
        Copy(GetString(ordinal).ToCharArray(), offset, buffer, index, length);
    static long Copy<T>(T[] data, long offset, T[]? buffer, int index, int length)
    {
        if (buffer == null) return data.Length;
        int n = Math.Min(length, data.Length - checked((int)offset));
        Array.Copy(data, offset, buffer, index, n);
        return n;
    }

    public bool GetBoolean(int ordinal) => (bool)GetValue(ordinal);
    public byte GetByte(int ordinal) => (byte)GetValue(ordinal);
    public short GetInt16(int ordinal) => (short)GetValue(ordinal);
    public int GetInt32(int ordinal) => (int)GetValue(ordinal);
    public long GetInt64(int ordinal) => (long)GetValue(ordinal);
    public float GetFloat(int ordinal) => (float)GetValue(ordinal);
    public double GetDouble(int ordinal) => (double)GetValue(ordinal);
    public decimal GetDecimal(int ordinal) => (decimal)GetValue(ordinal);
    public DateTime GetDateTime(int ordinal) => (DateTime)GetValue(ordinal);
    public Guid GetGuid(int ordinal) => (Guid)GetValue(ordinal);
    public string GetString(int ordinal) => (string)GetValue(ordinal);
    public char GetChar(int ordinal) => (char)GetValue(ordinal);

    public void SetBoolean(int ordinal, bool value) => SetValue(ordinal, value);
    public void SetByte(int ordinal, byte value) => SetValue(ordinal, value);
    public void SetInt16(int ordinal, short value) => SetValue(ordinal, value);
    public void SetInt32(int ordinal, int value) => SetValue(ordinal, value);
    public void SetInt64(int ordinal, long value) => SetValue(ordinal, value);
    public void SetFloat(int ordinal, float value) => SetValue(ordinal, value);
    public void SetDouble(int ordinal, double value) => SetValue(ordinal, value);
    public void SetDecimal(int ordinal, decimal value) => SetValue(ordinal, value);
    public void SetDateTime(int ordinal, DateTime value) => SetValue(ordinal, value);
    public void SetGuid(int ordinal, Guid value) => SetValue(ordinal, value);
    public void SetString(int ordinal, string value) => SetValue(ordinal, value);
    public void SetChar(int ordinal, char value) => SetValue(ordinal, value);
}

public class SqlCeResultSet : SqlCeDataReader
{
    readonly SqlCeConnection connection;
    readonly SqlCeTransaction? transaction;
    readonly RowBinding binding;
    int position = -1;
    bool editing;

    internal SqlCeResultSet(SqlCeCommand command, DataTable data, ResultSetOptions options)
        : base(data, -1, null)
    {
        connection = command.Connection!;
        transaction = command.Transaction;
        binding = data.ExtendedProperties["Binding"] as RowBinding ??
            throw new NotSupportedException("Result sets require a single table projection.");
        Updatable = options.HasFlag(ResultSetOptions.Updatable);
        Scrollable = options.HasFlag(ResultSetOptions.Scrollable);
    }

    public bool Updatable { get; }
    public bool Scrollable { get; }

    void EnsureWritable()
    {
        if (IsClosed || !Updatable) throw new InvalidOperationException("The result set is not writable.");
    }

    void CancelEdit()
    {
        if (editing) table.Rows[position].CancelEdit();
        editing = false;
    }

    public override bool Read()
    {
        CancelEdit();
        bool found = base.Read();
        position = found ? position + 1 : table.Rows.Count;
        return found;
    }

    public override void Close()
    {
        CancelEdit();
        base.Close();
    }

    bool Move(int target)
    {
        if (IsClosed) throw new InvalidOperationException();
        CancelEdit();
        reader.Close();
        reader = table.CreateDataReader();
        position = -1;
        if (target < 0) return false;
        while (position < target)
            if (!Read()) return false;
        return true;
    }

    public bool ReadAbsolute(int index)
    {
        if (!Scrollable) throw new InvalidOperationException();
        return Move(index < 0 ? table.Rows.Count + index : index);
    }

    public bool ReadFirst() => ReadAbsolute(0);
    public bool ReadLast() => ReadAbsolute(-1);
    public bool ReadRelative(int offset)
    {
        if (!Scrollable) throw new InvalidOperationException();
        return Move(position + offset);
    }
    public bool ReadPrevious() => ReadRelative(-1);

    public SqlCeUpdatableRecord CreateRecord()
    {
        EnsureWritable();
        return new SqlCeUpdatableRecord(table);
    }

    public void SetValue(int ordinal, object? value)
    {
        EnsureWritable();
        var row = table.Rows[position];
        if (!editing) row.BeginEdit();
        editing = true;
        row[ordinal] = value ?? DBNull.Value;
    }

    public int SetValues(params object[] values)
    {
        int n = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < n; i++) SetValue(i, values[i]);
        return n;
    }

    public void SetBoolean(int ordinal, bool value) => SetValue(ordinal, value);
    public void SetByte(int ordinal, byte value) => SetValue(ordinal, value);
    public void SetInt16(int ordinal, short value) => SetValue(ordinal, value);
    public void SetInt32(int ordinal, int value) => SetValue(ordinal, value);
    public void SetInt64(int ordinal, long value) => SetValue(ordinal, value);
    public void SetFloat(int ordinal, float value) => SetValue(ordinal, value);
    public void SetDouble(int ordinal, double value) => SetValue(ordinal, value);
    public void SetDecimal(int ordinal, decimal value) => SetValue(ordinal, value);
    public void SetDateTime(int ordinal, DateTime value) => SetValue(ordinal, value);
    public void SetGuid(int ordinal, Guid value) => SetValue(ordinal, value);
    public void SetString(int ordinal, string value) => SetValue(ordinal, value);
    public void SetChar(int ordinal, char value) => SetValue(ordinal, value);

    public void Insert(SqlCeUpdatableRecord record) => Insert(record, DbInsertOptions.KeepCurrentPosition);

    public void Insert(SqlCeUpdatableRecord record, DbInsertOptions options)
    {
        EnsureWritable();
        if (record.Row.Table != table || options is not (DbInsertOptions.KeepCurrentPosition or DbInsertOptions.PositionOnInsertedRow))
            throw new ArgumentException("Invalid insert record or option.");
        var db = connection.Snapshot(transaction, true);
        var heap = Target(db);
        var values = Enumerable.Repeat<object>(DBNull.Value, heap.Columns.Length).ToArray();
        CopyFields(record.Row, values);
        var bytes = heap.Encode(values);
        heap.Rows.Add(bytes);
        db.Save(heap);
        connection.Apply(db);
        binding.Rows.Add(new(heap.Rows.Count - 1, bytes));
        table.Rows.Add(record.Row.ItemArray);
        if (options == DbInsertOptions.PositionOnInsertedRow) Move(table.Rows.Count - 1);
    }

    Heap Target(Sdf db)
    {
        var heap = db.Table(table.TableName, true);
        if (!heap.Columns.SequenceEqual(binding.Columns)) throw new DBConcurrencyException("Table schema changed.");
        return heap;
    }

    void CopyFields(DataRow row, object[] values)
    {
        for (int i = 0; i < FieldCount; i++) values[binding.Ordinals[i]] = row[i];
    }

    public void Update() => SaveRow(false);
    public void Delete() => SaveRow(true);

    void SaveRow(bool delete)
    {
        EnsureWritable();
        var source = binding.Rows[position];
        var db = connection.Snapshot(transaction, true);
        var heap = Target(db);
        if (source.Index >= heap.Rows.Count || !source.Bytes.AsSpan().SequenceEqual(heap.Rows[source.Index]))
            throw new DBConcurrencyException("The selected record changed.");
        if (delete) heap.Rows.RemoveAt(source.Index);
        else
        {
            var values = heap.Decode(source.Bytes);
            CopyFields(table.Rows[position], values);
            heap.Rows[source.Index] = heap.Encode(values);
        }
        db.Save(heap, delete);
        connection.Apply(db);
        if (delete)
        {
            CancelEdit();
            binding.Rows.RemoveAt(position);
            for (int i = 0; i < binding.Rows.Count; i++)
                if (binding.Rows[i].Index > source.Index)
                    binding.Rows[i] = binding.Rows[i] with { Index = binding.Rows[i].Index - 1 };
            table.Rows.RemoveAt(position);
            Move(position - 1);
        }
        else
        {
            table.Rows[position].EndEdit();
            editing = false;
            binding.Rows[position] = new(source.Index, heap.Rows[source.Index]);
        }
    }
}
