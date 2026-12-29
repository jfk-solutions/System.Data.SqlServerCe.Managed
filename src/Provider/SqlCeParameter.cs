using System.Collections;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Data.SqlTypes;
using System.Globalization;

namespace System.Data.SqlServerCe;

public sealed class SqlCeParameter : DbParameter, ICloneable
{
    static readonly Dictionary<SqlDbType, DbType> Types = new()
    {
        [SqlDbType.Int] = DbType.Int32, [SqlDbType.BigInt] = DbType.Int64,
        [SqlDbType.SmallInt] = DbType.Int16, [SqlDbType.TinyInt] = DbType.Byte,
        [SqlDbType.NVarChar] = DbType.String, [SqlDbType.VarBinary] = DbType.Binary,
        [SqlDbType.Image] = DbType.Binary, [SqlDbType.NText] = DbType.String,
        [SqlDbType.Float] = DbType.Double, [SqlDbType.Real] = DbType.Single,
        [SqlDbType.UniqueIdentifier] = DbType.Guid, [SqlDbType.Bit] = DbType.Boolean,
        [SqlDbType.DateTime] = DbType.DateTime, [SqlDbType.Decimal] = DbType.Decimal,
        [SqlDbType.Money] = DbType.Currency, [SqlDbType.Binary] = DbType.Binary,
        [SqlDbType.NChar] = DbType.StringFixedLength, [SqlDbType.Timestamp] = DbType.Binary
    };
    SqlDbType type = SqlDbType.NVarChar;
    DbType dbType = DbType.String;
    bool explicitType;
    internal bool HasDeclaredType => explicitType;
    object? data;
    int size;
    byte precision, scale;
    string name = "", sourceColumn = "";
    DataRowVersion sourceVersion = DataRowVersion.Current;
    internal SqlCeParameterCollection? Owner { get; set; }

    public SqlCeParameter() { }
    public SqlCeParameter(string name, object value) { ParameterName = name; Value = value; }
    public SqlCeParameter(string name, SqlDbType dataType) { ParameterName = name; SqlDbType = dataType; }
    public SqlCeParameter(string name, SqlDbType dataType, int size) : this(name, dataType) => Size = size;
    public SqlCeParameter(string name, SqlDbType dataType, int size, string sourceColumn) : this(name, dataType, size)
        => SourceColumn = sourceColumn;

    public SqlCeParameter(string parameterName, SqlDbType dbType, int size, bool isNullable,
        byte precision, byte scale, string sourceColumn, DataRowVersion sourceVersion, object? value)
        : this(parameterName, dbType, size, ParameterDirection.Input, isNullable, precision, scale,
            sourceColumn, sourceVersion, value) { }

    public SqlCeParameter(string parameterName, SqlDbType dbType, int size, ParameterDirection direction,
        bool isNullable, byte precision, byte scale, string sourceColumn, DataRowVersion sourceVersion, object? value)
        : this(parameterName, dbType, size, sourceColumn)
    {
        Direction = direction;
        IsNullable = isNullable;
        Precision = precision;
        Scale = scale;
        SourceVersion = sourceVersion;
        Value = value;
    }

    static SqlDbType Infer(object value) => value switch
    {
        int or uint or SqlInt32 => SqlDbType.Int,
        long or ulong or SqlInt64 => SqlDbType.BigInt,
        short or ushort or SqlInt16 => SqlDbType.SmallInt,
        byte or sbyte or SqlByte => SqlDbType.TinyInt,
        byte[] or SqlBinary => SqlDbType.VarBinary,
        double or SqlDouble => SqlDbType.Float,
        float or SqlSingle => SqlDbType.Real,
        Guid or SqlGuid => SqlDbType.UniqueIdentifier,
        bool or SqlBoolean => SqlDbType.Bit,
        DateTime or SqlDateTime => SqlDbType.DateTime,
        decimal or SqlDecimal => SqlDbType.Decimal,
        SqlMoney => SqlDbType.Money,
        string or char or SqlString => SqlDbType.NVarChar,
        _ => throw new ArgumentException($"No SQL CE type for {value.GetType()}.")
    };

    [DbProviderSpecificTypeProperty(true)]
    public SqlDbType SqlDbType
    {
        get => type;
        set
        {
            if (explicitType && type == value) return;
            if (!Types.ContainsKey(value)) throw new ArgumentException($"Unsupported SQL CE type {value}.");
            type = value;
            dbType = Types[value];
            explicitType = true;
        }
    }

    public override DbType DbType
    {
        get => dbType;
        set
        {
            SqlDbType = value switch
            {
                DbType.SByte => SqlDbType.TinyInt,
                DbType.UInt16 => SqlDbType.SmallInt,
                DbType.UInt32 => SqlDbType.Int,
                DbType.UInt64 => SqlDbType.BigInt,
                DbType.Binary => SqlDbType.VarBinary,
                DbType.String => SqlDbType.NVarChar,
                _ => Types.ContainsValue(value) ? Types.First(p => p.Value == value).Key :
                    throw new ArgumentException($"No mapping exists from DbType {value} to a known SqlDbType.")
            };
            // Multiple CLR integer types map to the same SQL CE storage type.
            dbType = value;
        }
    }

    public override void ResetDbType() => SqlDbType = SqlDbType.NVarChar;
    public override ParameterDirection Direction
    {
        get => ParameterDirection.Input;
        set
        {
            if (value != ParameterDirection.Input)
                throw new InvalidOperationException($"Invalid direction '{value}' for '{ParameterName}' parameter.");
        }
    }

    public override bool IsNullable { get; set; }
    [AllowNull]
    public override string ParameterName
    {
        get => name;
        set
        {
            if (value is { Length: > 128 })
                throw new ArgumentOutOfRangeException(nameof(ParameterName));
            Owner?.CheckName(value ?? "", this);
            name = value ?? "";
        }
    }
    [AllowNull] public override string SourceColumn { get => sourceColumn; set => sourceColumn = value ?? ""; }
    public override DataRowVersion SourceVersion
    {
        get => sourceVersion;
        set => sourceVersion = Enum.IsDefined(value) ? value : throw new ArgumentOutOfRangeException(nameof(SourceVersion));
    }
    // CE ignores assignments, including those from DbCommandBuilder.
    public override bool SourceColumnNullMapping { get => false; set { } }
    public int Offset { get => 0; set { } }
    public override int Size
    {
        get => size;
        set => size = value >= 0 ? value : throw new ArgumentOutOfRangeException(nameof(Size));
    }
    // CE exposes these on the concrete parameter only. DbParameter and
    // IDbDataParameter keep the base class defaults.
    public new byte Precision
    {
        get => precision != 0 ? precision : DecimalMetadata().Precision;
        set => precision = value <= 38 ? value : throw new ArgumentOutOfRangeException(nameof(Precision));
    }
    public new byte Scale
    {
        get => scale != 0 ? scale : DecimalMetadata().Scale;
        set => scale = value <= Precision ? value : throw new ArgumentOutOfRangeException(nameof(Scale));
    }

    (byte Precision, byte Scale) DecimalMetadata()
    {
        if (type != SqlDbType.Decimal || data is null or DBNull or INullable { IsNull: true }) return default;
        var number = data is SqlDecimal sql ? sql : new SqlDecimal(Convert.ToDecimal(RecordValues.Unwrap(data)));
        return (number.Precision, number.Scale);
    }

    static object UnderlyingValue(object value) => value is Enum
        ? Convert.ChangeType(value, Enum.GetUnderlyingType(value.GetType())) : value;

    public override object? Value
    {
        get => data;
        set
        {
            if (!explicitType && value is not (null or DBNull))
            {
                object scalar = UnderlyingValue(value);
                type = Infer(scalar);
                dbType = scalar switch
                {
                    sbyte => DbType.SByte, ushort => DbType.UInt16,
                    uint => DbType.UInt32, ulong => DbType.UInt64, _ => Types[type]
                };
            }
            data = value;
        }
    }

    internal void ThrowTruncation(int limit, int length) =>
        throw new InvalidOperationException(type == SqlDbType.Binary
            ? $"{name} : Byte array truncation to a length of {limit}."
            : $"{name} : String truncation: max={limit}, len={length}");

    internal SqlCeParameter Rebind(SqlDbType originalType, int originalSize, byte originalPrecision, byte originalScale)
    {
        // The current input limit applies before padding to the prepared width.
        object input = Bind(preserveDecimal: true);
        if (size > 0 && originalType is SqlDbType.NChar or SqlDbType.NVarChar && input is not (string or DBNull))
        {
            string text = Convert.ToString(input, System.Globalization.CultureInfo.CurrentCulture) ?? "";
            input = text.Length > size ? text[..size] : text;
        }
        if (size == 0 && originalSize > 0)
        {
            if (input is string text && text.Length > originalSize)
                throw new InvalidOperationException($"{name} : String truncation: max={originalSize}, len={text.Length}");
            if (input is byte[] bytes && bytes.Length > originalSize)
                throw new InvalidOperationException($"{name} : Byte array truncation to a length of {originalSize}.");
        }
        return new SqlCeParameter(name, originalType, originalSize)
            { precision = originalPrecision, scale = originalScale, Value = input };
    }

    internal object Bind(bool preserveDecimal = false)
    {
        object value = data is SqlDecimal { IsNull: false } number && (preserveDecimal || number.Precision > 28)
            ? number : RecordValues.Unwrap(data) ?? throw new ArgumentNullException(ParameterName);
        int limit = size;
        if (explicitType && type is SqlDbType.NChar or SqlDbType.NVarChar)
        {
            if (size == 0 && value is string { Length: > 4000 } text)
                throw new InvalidOperationException($"{name} : String truncation: max=4000, len={text.Length}");
            limit = Math.Min(size, 4000);
        }
        else if (explicitType && type is SqlDbType.Binary or SqlDbType.VarBinary)
        {
            if (size == 0 && value is byte[] { Length: > 8000 })
                throw new InvalidOperationException($"{name} : Byte array truncation to a length of 8000.");
            limit = Math.Min(size, 8000);
        }
        if (limit == 0 || value is Enum) return UnderlyingValue(value);
        return value switch
        {
            string s when s.Length > limit => s[..limit],
            byte[] b when b.Length > limit => b[..limit],
            _ => value
        };
    }

    public override string ToString() => name;

    object ICloneable.Clone()
    {
        var copy = (SqlCeParameter)MemberwiseClone();
        copy.Owner = null;
        if (data is ICloneable cloneable) copy.data = cloneable.Clone();
        return copy;
    }
}

public sealed class SqlCeParameterCollection : DbParameterCollection
{
    readonly List<SqlCeParameter> items = [];
    internal SqlCeParameterCollection() { }
    public override int Count => items.Count;
    public override object SyncRoot => ((ICollection)items).SyncRoot;
    public override bool IsReadOnly => false;
    public override bool IsFixedSize => false;
    public override bool IsSynchronized => false;
    public new SqlCeParameter this[int index]
    {
        get => (uint)index < (uint)Count ? items[index] : throw new IndexOutOfRangeException($"Parameter index {index}.");
        set
        {
            var old = this[index];
            if (ReferenceEquals(old, value)) return;
            Attach(value, old);
            old.Owner = null;
            items[index] = value;
        }
    }

    int Find(string name)
    {
        int i = FindName(name);
        return i >= 0 ? i : throw new IndexOutOfRangeException(name);
    }
    public new SqlCeParameter this[string parameterName] { get => this[Find(parameterName)]; set => this[Find(parameterName)] = value; }

    internal void CheckName(string name, SqlCeParameter? except)
    {
        int index = FindName(name);
        if (index >= 0 && items[index] != except) throw new ArgumentException("Duplicate parameter name.");
    }

    void Attach(SqlCeParameter parameter, SqlCeParameter? replacing)
    {
        ArgumentNullException.ThrowIfNull(parameter, "value");
        if (parameter.Owner != null) throw new ArgumentException("The parameter already belongs to a collection.");
        if (NamePart(parameter.ParameterName).IsEmpty)
        {
            int id = 1;
            while (Contains("Parameter" + id)) id++;
            parameter.ParameterName = "Parameter" + id;
        }
        CheckName(parameter.ParameterName, replacing);
        // Adding also checks the unprefixed form. Renaming and looking up an
        // existing parameter only remove one leading '@'.
        if (parameter.ParameterName.StartsWith("@@", StringComparison.Ordinal))
            CheckName(parameter.ParameterName[1..], replacing);
        parameter.Owner = this;
    }

    public SqlCeParameter Add(SqlCeParameter value)
    {
        Attach(value, null);
        items.Add(value);
        return value;
    }
    public SqlCeParameter AddWithValue(string parameterName, object value) => Add(new SqlCeParameter(parameterName, value));
    [Obsolete("Add(String parameterName, Object value) has been deprecated.  Use AddWithValue(String parameterName, Object value).", false)]
    public SqlCeParameter Add(string parameterName, object value) => AddWithValue(parameterName, value);
    public SqlCeParameter Add(string parameterName, SqlDbType type) => Add(new SqlCeParameter(parameterName, type));
    public SqlCeParameter Add(string parameterName, SqlDbType type, int size) => Add(new SqlCeParameter(parameterName, type, size));
    public SqlCeParameter Add(string parameterName, SqlDbType type, int size, string sourceColumn)
        => Add(new SqlCeParameter(parameterName, type, size, sourceColumn));
    public override int Add(object value) { Add((SqlCeParameter)value); return Count - 1; }
    public override void AddRange(Array values)
    {
        ArgumentNullException.ThrowIfNull(values);
        // CE checks the entire array for invalid element types and nulls
        // before attaching anything. Ownership and name checks happen in order.
        foreach (object? value in values) ArgumentNullException.ThrowIfNull((SqlCeParameter?)value, nameof(value));
        foreach (SqlCeParameter parameter in values) Add(parameter);
    }
    public override void Clear()
    {
        foreach (var item in items) item.Owner = null;
        items.Clear();
    }
    public override bool Contains(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return IndexOf(value) >= 0;
    }
    public override bool Contains(string value) => FindName(value) >= 0;
    public override void CopyTo(Array array, int index) => ((ICollection)items).CopyTo(array, index);
    public override IEnumerator GetEnumerator() => items.GetEnumerator();
    public override int IndexOf(object value) => value == null ? -1 : items.IndexOf((SqlCeParameter)value);
    static ReadOnlySpan<char> NamePart(string name) => name.StartsWith('@') ? name.AsSpan(1) : name.AsSpan();
    int FindName(string parameterName)
    {
        if (parameterName == null) return -1;
        var name = NamePart(parameterName);
        for (int i = 0; i < items.Count; i++)
            if (NamePart(items[i].ParameterName).Equals(name, StringComparison.OrdinalIgnoreCase))
                return i;
        return -1;
    }

    // IndexOf and RemoveAt use linguistic comparison. The string indexer,
    // Contains and duplicate validation use the stricter name lookup above.
    public override int IndexOf(string parameterName)
    {
        if (parameterName == null) return -1;
        const CompareOptions options = CompareOptions.IgnoreCase | CompareOptions.IgnoreWidth | CompareOptions.IgnoreKanaType;
        var name = ExpandName(NamePart(parameterName));
        for (int i = 0; i < items.Count; i++)
        {
            var candidate = ExpandName(NamePart(items[i].ParameterName));
            if (CultureInfo.InvariantCulture.CompareInfo.Compare(candidate, name, options) == 0) return i;
        }
        return -1;
    }

    // SQL CE 4 name comparison expands these letters even when the
    // runtime's ICU collation assigns a distinct secondary weight.
    static ReadOnlySpan<char> ExpandName(ReadOnlySpan<char> name)
    {
        if (name.IndexOfAny("ÆæßẞÞþŒœ") < 0) return name;
        return name.ToString().Replace("Æ", "AE").Replace("æ", "ae")
            .Replace("ß", "ss").Replace("ẞ", "SS").Replace("Þ", "TH").Replace("þ", "th")
            .Replace("Œ", "OE").Replace("œ", "oe");
    }
    public override void Insert(int index, object value)
    {
        if (index == -1) index = Count;
        if ((uint)index > (uint)Count) throw new ArgumentOutOfRangeException(nameof(index));
        var parameter = (SqlCeParameter)value;
        Attach(parameter, null);
        items.Insert(index, parameter);
    }
    public override void Remove(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        int index = IndexOf(value);
        if (index < 0) throw new ArgumentException("Parameter not in collection.");
        RemoveAt(index);
    }
    public override void RemoveAt(int index)
    {
        this[index].Owner = null;
        items.RemoveAt(index);
    }
    public override void RemoveAt(string parameterName) => RemoveAt(IndexOf(parameterName));
    protected override DbParameter GetParameter(int index) => this[index];
    protected override DbParameter GetParameter(string name) => this[name];
    protected override void SetParameter(int index, DbParameter value) => this[index] = (SqlCeParameter)value;
    protected override void SetParameter(string name, DbParameter value) => this[name] = (SqlCeParameter)value;
}
