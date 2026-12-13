using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace System.Data.SqlServerCe;

public sealed class SqlCeParameter : DbParameter
{
    static readonly Dictionary<SqlDbType, DbType> Types = new()
    {
        [SqlDbType.Int] = DbType.Int32, [SqlDbType.BigInt] = DbType.Int64,
        [SqlDbType.SmallInt] = DbType.Int16, [SqlDbType.TinyInt] = DbType.Byte,
        [SqlDbType.NVarChar] = DbType.String, [SqlDbType.VarBinary] = DbType.Binary,
        [SqlDbType.Image] = DbType.Binary, [SqlDbType.NText] = DbType.String,
        [SqlDbType.Float] = DbType.Double, [SqlDbType.Real] = DbType.Single,
        [SqlDbType.UniqueIdentifier] = DbType.Guid, [SqlDbType.Bit] = DbType.Boolean,
        [SqlDbType.DateTime] = DbType.DateTime, [SqlDbType.Decimal] = DbType.Decimal
    };
    SqlDbType? type;
    public SqlCeParameter() { }
    public SqlCeParameter(string name, object value) { ParameterName = name; Value = value; }
    public SqlCeParameter(string name, SqlDbType type) { ParameterName = name; SqlDbType = type; }
    public SqlCeParameter(string name, SqlDbType type, int size) : this(name, type) => Size = size;
    public SqlCeParameter(string name, SqlDbType type, int size, string sourceColumn) : this(name, type, size)
        => SourceColumn = sourceColumn;

    public SqlDbType SqlDbType
    {
        get => type ?? (Value switch
        {
            int => SqlDbType.Int, long => SqlDbType.BigInt, short => SqlDbType.SmallInt,
            byte => SqlDbType.TinyInt, byte[] => SqlDbType.VarBinary, double => SqlDbType.Float,
            float => SqlDbType.Real, Guid => SqlDbType.UniqueIdentifier, bool => SqlDbType.Bit,
            DateTime => SqlDbType.DateTime, decimal => SqlDbType.Decimal, _ => SqlDbType.NVarChar
        });
        set => type = value;
    }
    public override DbType DbType
    {
        get => Types[SqlDbType];
        set => SqlDbType = Types.First(p => p.Value == value).Key;
    }
    public override void ResetDbType() => type = null;
    public override ParameterDirection Direction { get; set; } = ParameterDirection.Input;
    public override bool IsNullable { get; set; }
    [AllowNull] public override string ParameterName { get; set; } = "";
    [AllowNull] public override string SourceColumn { get; set; } = "";
    public override object? Value { get; set; }
    public override bool SourceColumnNullMapping { get; set; }
    public override int Size { get; set; }
}

public sealed class SqlCeParameterCollection : DbParameterCollection
{
    readonly List<SqlCeParameter> items = [];
    internal SqlCeParameterCollection() { }
    public override int Count => items.Count;
    public override object SyncRoot => ((ICollection)items).SyncRoot;
    public new SqlCeParameter this[int i] { get => items[i]; set => items[i] = value; }
    public new SqlCeParameter this[string name] { get => items[IndexOf(name)]; set => items[IndexOf(name)] = value; }
    public SqlCeParameter Add(SqlCeParameter value) { items.Add(value); return value; }
    public SqlCeParameter AddWithValue(string name, object value) => Add(new SqlCeParameter(name, value));
    public SqlCeParameter Add(string name, object value) => AddWithValue(name, value);
    public SqlCeParameter Add(string name, SqlDbType type) => Add(new SqlCeParameter(name, type));
    public SqlCeParameter Add(string name, SqlDbType type, int size) => Add(new SqlCeParameter(name, type, size));
    public SqlCeParameter Add(string name, SqlDbType type, int size, string sourceColumn)
        => Add(new SqlCeParameter(name, type, size, sourceColumn));
    public override int Add(object value) { Add((SqlCeParameter)value); return Count - 1; }
    public override void AddRange(Array values) { foreach (var v in values) Add(v!); }
    public override void Clear() => items.Clear();
    public override bool Contains(object value) => IndexOf(value) >= 0;
    public override bool Contains(string value) => IndexOf(value) >= 0;
    public override void CopyTo(Array array, int index) => ((ICollection)items).CopyTo(array, index);
    public override IEnumerator GetEnumerator() => items.GetEnumerator();
    public override int IndexOf(object value) => value is SqlCeParameter p ? items.IndexOf(p) : -1;
    public override int IndexOf(string name) => items.FindIndex(p =>
        p.ParameterName.TrimStart('@').Equals(name.TrimStart('@'), StringComparison.OrdinalIgnoreCase));
    public override void Insert(int index, object value) => items.Insert(index, (SqlCeParameter)value);
    public override void Remove(object value) => items.Remove((SqlCeParameter)value);
    public override void RemoveAt(int index) => items.RemoveAt(index);
    public override void RemoveAt(string name) => RemoveAt(IndexOf(name));
    protected override DbParameter GetParameter(int index) => this[index];
    protected override DbParameter GetParameter(string name) => this[name];
    protected override void SetParameter(int index, DbParameter value) => this[index] = (SqlCeParameter)value;
    protected override void SetParameter(string name, DbParameter value) => this[name] = (SqlCeParameter)value;
}
