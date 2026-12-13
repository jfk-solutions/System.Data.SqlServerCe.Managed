using System.Collections;
using System.Data.Common;

namespace System.Data.SqlServerCe;

public class SqlCeDataReader : DbDataReader
{
    readonly DataTableReader reader;
    readonly SqlCeConnection? close;
    internal SqlCeDataReader(DataTableReader reader, int affected, SqlCeConnection? close)
    {
        this.reader = reader;
        RecordsAffected = affected;
        this.close = close;
    }

    public override int RecordsAffected { get; }
    public override int Depth => reader.Depth;
    public override int FieldCount => reader.FieldCount;
    public override bool HasRows => reader.HasRows;
    public override bool IsClosed => reader.IsClosed;
    public override object this[int ordinal] => reader[ordinal];
    public override object this[string name] => reader[name];
    public override bool Read() => reader.Read();
    public override bool NextResult() => reader.NextResult();
    public override void Close()
    {
        if (reader.IsClosed) return;
        reader.Close();
        close?.Close();
    }
    public override IEnumerator GetEnumerator() => new DbEnumerator(this, false);
    public override DataTable GetSchemaTable() => reader.GetSchemaTable();
    public override int GetOrdinal(string name) => reader.GetOrdinal(name);
    public override int GetValues(object[] values) => reader.GetValues(values);
    public override long GetBytes(int ordinal, long offset, byte[]? buffer, int index, int length) =>
        reader.GetBytes(ordinal, offset, buffer, index, length);
    public override long GetChars(int ordinal, long offset, char[]? buffer, int index, int length) =>
        reader.GetChars(ordinal, offset, buffer, index, length);
    public override bool IsDBNull(int ordinal) => reader.IsDBNull(ordinal);
    public override object GetValue(int ordinal) => reader.GetValue(ordinal);
    public override string GetName(int ordinal) => reader.GetName(ordinal);
    public override Type GetFieldType(int ordinal) => reader.GetFieldType(ordinal);
    public override string GetDataTypeName(int ordinal) => reader.GetDataTypeName(ordinal);
    public override bool GetBoolean(int ordinal) => reader.GetBoolean(ordinal);
    public override byte GetByte(int ordinal) => reader.GetByte(ordinal);
    public override char GetChar(int ordinal) => reader.GetChar(ordinal);
    public override DateTime GetDateTime(int ordinal) => reader.GetDateTime(ordinal);
    public override decimal GetDecimal(int ordinal) => reader.GetDecimal(ordinal);
    public override double GetDouble(int ordinal) => reader.GetDouble(ordinal);
    public override float GetFloat(int ordinal) => reader.GetFloat(ordinal);
    public override Guid GetGuid(int ordinal) => reader.GetGuid(ordinal);
    public override short GetInt16(int ordinal) => reader.GetInt16(ordinal);
    public override int GetInt32(int ordinal) => reader.GetInt32(ordinal);
    public override long GetInt64(int ordinal) => reader.GetInt64(ordinal);
    public override string GetString(int ordinal) => reader.GetString(ordinal);
}
