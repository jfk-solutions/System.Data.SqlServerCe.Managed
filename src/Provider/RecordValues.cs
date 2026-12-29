using System.Collections;
using System.Data.SqlTypes;

namespace System.Data.SqlServerCe;

public enum ResultSetSensitivity { Asensitive, Insensitive, Sensitive }

public sealed class ResultSetEnumerator : IEnumerator
{
    readonly SqlCeResultSet result;
    public ResultSetEnumerator(SqlCeResultSet resultSet)
    {
        result = resultSet;
        Reset();
    }

    SqlCeUpdatableRecord? current;
    public SqlCeUpdatableRecord Current => current!;
    object IEnumerator.Current => Current;

    public bool MoveNext()
    {
        current = result.Read() ? result.SnapshotRecord() : null;
        return current != null;
    }

    public void Reset()
    {
        if (!result.Scrollable) throw new InvalidOperationException("The cursor is not scrollable.");
        result.Move(-1);
        current = null;
    }
}

internal static class RecordValues
{
    internal static object? Unwrap(object? value) => value switch
    {
        INullable { IsNull: true } => DBNull.Value,
        SqlByte v => v.Value,
        SqlInt16 v => v.Value,
        SqlInt32 v => v.Value,
        SqlInt64 v => v.Value,
        SqlSingle v => v.Value,
        SqlDouble v => v.Value,
        SqlMoney v => v.Value,
        SqlDecimal v => v.Value,
        SqlDateTime v => v.Value,
        SqlBoolean v => v.Value,
        SqlGuid v => v.Value,
        SqlString v => v.Value,
        SqlBinary v => v.Value,
        SqlBytes bytes => bytes.Value,
        SqlChars chars => new string(chars.Value),
        char[] chars => new string(chars),
        _ => value
    };

    static int PatchSize(int original, long offset, int available, int index, ref int length)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(offset);
        if ((uint)index > available || (index == available && length != 0))
            throw new ArgumentOutOfRangeException(nameof(index));
        if (length < 0) throw new IndexOutOfRangeException();
        length = Math.Min(length, available - index);
        return Math.Max(original, checked((int)offset + length));
    }

    internal static byte[] Patch(byte[]? original, long offset, byte[] buffer, int index, int length)
    {
        int size = PatchSize(original?.Length ?? 0, offset, buffer.Length, index, ref length);
        var result = original != null && size == original.Length ? original : new byte[size];
        if (result != original) original?.CopyTo(result, 0);
        buffer.AsSpan(index, length).CopyTo(result.AsSpan((int)offset));
        return result;
    }

    internal static string Patch(string? original, long offset, char[] buffer, int index, int length)
    {
        int size = PatchSize(original?.Length ?? 0, offset, buffer.Length, index, ref length);
        return string.Create(size, (original, offset, buffer, index, length), static (result, state) =>
        {
            var old = state.original.AsSpan();
            int start = (int)state.offset;
            old.CopyTo(result);
            if (start > old.Length) result[old.Length..start].Clear();
            state.buffer.AsSpan(state.index, state.length).CopyTo(result[start..]);
        });
    }
}

public partial class SqlCeUpdatableRecord
{
    public SqlMetaData GetSqlMetaData(int ordinal) => SqlMetaData.From(Table.Columns[ordinal]);

    public void SetBytes(int ordinal, long dataIndex, byte[]? buffer, int bufferIndex, int length)
    {
        if (buffer == null) { SetValue(ordinal, DBNull.Value); return; }
        var original = IsDBNull(ordinal) ? null : (byte[])RecordValues.Unwrap(GetValue(ordinal))!;
        SetValue(ordinal, RecordValues.Patch(original, dataIndex, buffer, bufferIndex, length));
    }

    public void SetChars(int ordinal, long dataIndex, char[]? buffer, int bufferIndex, int length)
    {
        if (buffer == null) { SetValue(ordinal, DBNull.Value); return; }
        var original = IsDBNull(ordinal) ? null : (string)GetValue(ordinal);
        SetValue(ordinal, RecordValues.Patch(original, dataIndex, buffer, bufferIndex, length));
    }

    public SqlByte GetSqlByte(int ordinal) => IsDBNull(ordinal) ? SqlByte.Null : new SqlByte(GetByte(ordinal));
    public SqlInt16 GetSqlInt16(int ordinal) => IsDBNull(ordinal) ? SqlInt16.Null : new SqlInt16(GetInt16(ordinal));
    public SqlInt32 GetSqlInt32(int ordinal) => IsDBNull(ordinal) ? SqlInt32.Null : new SqlInt32(GetInt32(ordinal));
    public SqlInt64 GetSqlInt64(int ordinal) => IsDBNull(ordinal) ? SqlInt64.Null : new SqlInt64(GetInt64(ordinal));
    public SqlSingle GetSqlSingle(int ordinal) => IsDBNull(ordinal) ? SqlSingle.Null : new SqlSingle(GetFloat(ordinal));
    public SqlDouble GetSqlDouble(int ordinal) => IsDBNull(ordinal) ? SqlDouble.Null : new SqlDouble(GetDouble(ordinal));
    public SqlMoney GetSqlMoney(int ordinal) => IsDBNull(ordinal) ? SqlMoney.Null : new SqlMoney(GetDecimal(ordinal));
    public SqlDecimal GetSqlDecimal(int ordinal) => fields[ordinal] is SqlDecimal number
        ? number : IsDBNull(ordinal) ? SqlDecimal.Null : new SqlDecimal(GetDecimal(ordinal));
    public SqlDateTime GetSqlDateTime(int ordinal) => IsDBNull(ordinal) ? SqlDateTime.Null : new SqlDateTime(GetDateTime(ordinal));
    public SqlBoolean GetSqlBoolean(int ordinal) => IsDBNull(ordinal) ? SqlBoolean.Null : new SqlBoolean(GetBoolean(ordinal));
    public SqlGuid GetSqlGuid(int ordinal) => IsDBNull(ordinal) ? SqlGuid.Null : new SqlGuid(GetGuid(ordinal));
    public SqlString GetSqlString(int ordinal) => IsDBNull(ordinal) ? SqlString.Null : new SqlString(GetString(ordinal));
    public SqlBinary GetSqlBinary(int ordinal) => IsDBNull(ordinal) ? SqlBinary.Null : new SqlBinary((byte[])RecordValues.Unwrap(GetValue(ordinal))!);

    public void SetSqlByte(int ordinal, SqlByte value) => SetTyped(ordinal, value, CeType.TinyInt);
    public void SetSqlInt16(int ordinal, SqlInt16 value) => SetTyped(ordinal, value, CeType.SmallInt);
    public void SetSqlInt32(int ordinal, SqlInt32 value) => SetTyped(ordinal, value, CeType.Int);
    public void SetSqlInt64(int ordinal, SqlInt64 value) => SetTyped(ordinal, value, CeType.BigInt);
    public void SetSqlSingle(int ordinal, SqlSingle value) => SetTyped(ordinal, value, CeType.Real);
    public void SetSqlDouble(int ordinal, SqlDouble value) => SetTyped(ordinal, value, CeType.Float);
    public void SetSqlMoney(int ordinal, SqlMoney value) => SetTyped(ordinal, value, CeType.Money);
    public void SetSqlDecimal(int ordinal, SqlDecimal value) => SetTyped(ordinal, value, CeType.Numeric);
    public void SetSqlDateTime(int ordinal, SqlDateTime value) => SetTyped(ordinal, value, CeType.DateTime);
    public void SetSqlBoolean(int ordinal, SqlBoolean value) => SetTyped(ordinal, value, CeType.Bit);
    public void SetSqlGuid(int ordinal, SqlGuid value) => SetTyped(ordinal, value, CeType.UniqueIdentifier);
    public void SetSqlString(int ordinal, SqlString value) => SetTyped(ordinal, value, CeType.NVarChar);
    public void SetSqlBinary(int ordinal, SqlBinary value) => SetTyped(ordinal, value, CeType.VarBinary);
}

public partial class SqlCeResultSet
{
    public SqlMetaData GetSqlMetaData(int ordinal) => SqlMetaData.From(table.Columns[ordinal]);

    // A pending default is a write instruction. Its value is only available after refetch.
    SqlCeUpdatableRecord? Pending(int ordinal)
    {
        if (edit?.IsSetAsDefault(ordinal) == true) throw new InvalidOperationException("Cannot fetch a pending default value.");
        return edit != null && edit.Changed(ordinal) ? edit : null;
    }

    public override object this[int index] => GetValue(index);
    public override object this[string name] => GetValue(GetOrdinal(name));
    // Keep exposed buffers separate from the materialized row so moving
    // the cursor can discard a partial edit. Image reads return a fresh copy.
    byte[]?[]? binaryReads;
    public override object GetValue(int ordinal)
    {
        if (Pending(ordinal) is { } row) return row.GetValue(ordinal);
        var value = base.GetValue(ordinal);
        if (value is not byte[] bytes) return value;
        if (((Column)table.Columns[ordinal].ExtendedProperties["Column"]!).Code == CeType.Image)
            return bytes.Clone();
        binaryReads ??= new byte[FieldCount][];
        return binaryReads[ordinal] ??= (byte[])bytes.Clone();
    }
    public override bool IsDBNull(int ordinal) => Pending(ordinal)?.IsDBNull(ordinal) ?? base.IsDBNull(ordinal);
    public override int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++) values[i] = GetValue(i);
        return count;
    }

    public override long GetBytes(int ordinal, long dataIndex, byte[]? buffer, int bufferIndex, int length)
    {
        if (Pending(ordinal) is { } row) return row.GetBytes(ordinal, dataIndex, buffer, bufferIndex, length);
        // A slice never hands out the backing array. Use the exposed inline
        // buffer if present, otherwise read directly from the materialized row.
        var value = binaryReads?[ordinal] ?? base.GetValue(ordinal);
        if (value is DBNull) throw new SqlNullValueException();
        return CopyField((byte[])value, dataIndex, buffer, bufferIndex, length);
    }
    public override long GetChars(int ordinal, long dataIndex, char[]? buffer, int bufferIndex, int length) =>
        Pending(ordinal)?.GetChars(ordinal, dataIndex, buffer, bufferIndex, length) ?? base.GetChars(ordinal, dataIndex, buffer, bufferIndex, length);
    public void SetBytes(int ordinal, long dataIndex, byte[]? buffer, int bufferIndex, int length)
    {
        var row = Edit();
        if (buffer == null || row.Changed(ordinal)) row.SetBytes(ordinal, dataIndex, buffer, bufferIndex, length);
        else
        {
            var original = IsDBNull(ordinal) ? null : (byte[])GetValue(ordinal);
            row.SetValue(ordinal, RecordValues.Patch(original, dataIndex, buffer, bufferIndex, length));
        }
    }

    public void SetChars(int ordinal, long dataIndex, char[]? buffer, int bufferIndex, int length)
    {
        var row = Edit();
        if (buffer == null || row.Changed(ordinal)) row.SetChars(ordinal, dataIndex, buffer, bufferIndex, length);
        else
        {
            var original = IsDBNull(ordinal) ? null : GetString(ordinal);
            row.SetValue(ordinal, RecordValues.Patch(original, dataIndex, buffer, bufferIndex, length));
        }
    }

    public override byte GetByte(int ordinal) => Pending(ordinal)?.GetByte(ordinal) ?? base.GetByte(ordinal);
    public override short GetInt16(int ordinal) => Pending(ordinal)?.GetInt16(ordinal) ?? base.GetInt16(ordinal);
    public override int GetInt32(int ordinal) => Pending(ordinal)?.GetInt32(ordinal) ?? base.GetInt32(ordinal);
    public override long GetInt64(int ordinal) => Pending(ordinal)?.GetInt64(ordinal) ?? base.GetInt64(ordinal);
    public override float GetFloat(int ordinal) => Pending(ordinal)?.GetFloat(ordinal) ?? base.GetFloat(ordinal);
    public override double GetDouble(int ordinal) => Pending(ordinal)?.GetDouble(ordinal) ?? base.GetDouble(ordinal);
    public override decimal GetDecimal(int ordinal) => Pending(ordinal)?.GetDecimal(ordinal) ?? base.GetDecimal(ordinal);
    public override DateTime GetDateTime(int ordinal) => Pending(ordinal)?.GetDateTime(ordinal) ?? base.GetDateTime(ordinal);
    public override bool GetBoolean(int ordinal) => Pending(ordinal)?.GetBoolean(ordinal) ?? base.GetBoolean(ordinal);
    public override Guid GetGuid(int ordinal) => Pending(ordinal)?.GetGuid(ordinal) ?? base.GetGuid(ordinal);
    public override string GetString(int ordinal) => Pending(ordinal)?.GetString(ordinal) ?? base.GetString(ordinal);

    public override SqlByte GetSqlByte(int ordinal) => base.GetSqlByte(ordinal);
    public override SqlInt16 GetSqlInt16(int ordinal) => base.GetSqlInt16(ordinal);
    public override SqlInt32 GetSqlInt32(int ordinal) => base.GetSqlInt32(ordinal);
    public override SqlInt64 GetSqlInt64(int ordinal) => base.GetSqlInt64(ordinal);
    public override SqlSingle GetSqlSingle(int ordinal) => base.GetSqlSingle(ordinal);
    public override SqlDouble GetSqlDouble(int ordinal) => base.GetSqlDouble(ordinal);
    public override SqlMoney GetSqlMoney(int ordinal) => base.GetSqlMoney(ordinal);
    public override SqlDecimal GetSqlDecimal(int ordinal) => Pending(ordinal)?.GetSqlDecimal(ordinal) ?? base.GetSqlDecimal(ordinal);
    public override SqlDateTime GetSqlDateTime(int ordinal) => base.GetSqlDateTime(ordinal);
    public override SqlBoolean GetSqlBoolean(int ordinal) => base.GetSqlBoolean(ordinal);
    public override SqlGuid GetSqlGuid(int ordinal) => base.GetSqlGuid(ordinal);
    public override SqlString GetSqlString(int ordinal) => base.GetSqlString(ordinal);
    public override SqlBinary GetSqlBinary(int ordinal) => base.GetSqlBinary(ordinal);

    public void SetSqlByte(int ordinal, SqlByte value) => Edit().SetSqlByte(ordinal, value);
    public void SetSqlInt16(int ordinal, SqlInt16 value) => Edit().SetSqlInt16(ordinal, value);
    public void SetSqlInt32(int ordinal, SqlInt32 value) => Edit().SetSqlInt32(ordinal, value);
    public void SetSqlInt64(int ordinal, SqlInt64 value) => Edit().SetSqlInt64(ordinal, value);
    public void SetSqlSingle(int ordinal, SqlSingle value) => Edit().SetSqlSingle(ordinal, value);
    public void SetSqlDouble(int ordinal, SqlDouble value) => Edit().SetSqlDouble(ordinal, value);
    public void SetSqlMoney(int ordinal, SqlMoney value) => Edit().SetSqlMoney(ordinal, value);
    public void SetSqlDecimal(int ordinal, SqlDecimal value) => Edit().SetSqlDecimal(ordinal, value);
    public void SetSqlDateTime(int ordinal, SqlDateTime value) => Edit().SetSqlDateTime(ordinal, value);
    public void SetSqlBoolean(int ordinal, SqlBoolean value) => Edit().SetSqlBoolean(ordinal, value);
    public void SetSqlGuid(int ordinal, SqlGuid value) => Edit().SetSqlGuid(ordinal, value);
    public void SetSqlString(int ordinal, SqlString value) => Edit().SetSqlString(ordinal, value);
    public void SetSqlBinary(int ordinal, SqlBinary value) => Edit().SetSqlBinary(ordinal, value);
}
