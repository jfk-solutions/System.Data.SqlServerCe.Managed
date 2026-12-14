using System.Data.SqlTypes;
using System.Globalization;

namespace System.Data.SqlServerCe;

public sealed class SqlMetaData
{
    const SqlCompareOptions DefaultComparison = SqlCompareOptions.IgnoreCase |
        SqlCompareOptions.IgnoreKanaType | SqlCompareOptions.IgnoreWidth;

    public static long Max => -1;
    public string Name { get; }
    public SqlDbType SqlDbType { get; }
    public DbType DbType { get; }
    public long MaxLength { get; }
    public byte Precision { get; }
    public byte Scale { get; }
    public long LocaleId { get; }
    public SqlCompareOptions CompareOptions { get; }
    public string TypeName => SqlDbType switch
    {
        SqlDbType.Timestamp => "rowversion", SqlDbType.Variant => "sql_variant",
        _ => SqlDbType.ToString().ToLowerInvariant()
    };

    static bool Text(SqlDbType type) => type is SqlDbType.Char or SqlDbType.VarChar or SqlDbType.Text
        or SqlDbType.NChar or SqlDbType.NVarChar or SqlDbType.NText;

    static bool Sized(SqlDbType type) => type is SqlDbType.Binary or SqlDbType.VarBinary
        or SqlDbType.Char or SqlDbType.NChar or SqlDbType.VarChar or SqlDbType.NVarChar;

    public SqlMetaData(string name, SqlDbType dbType)
        : this(name, dbType, Max, 18, 0, CultureInfo.CurrentCulture.LCID, DefaultComparison, null)
    {
        if (Sized(dbType)) throw new ArgumentException("A length is required.", nameof(dbType));
    }

    public SqlMetaData(string name, SqlDbType dbType, long maxLength)
        : this(name, dbType, maxLength, 18, 0, CultureInfo.CurrentCulture.LCID, DefaultComparison, null)
    {
        if (!Sized(dbType) && dbType is not (SqlDbType.Image or SqlDbType.NText or SqlDbType.Text))
            throw new ArgumentException("Unexpected length.", nameof(dbType));
        if (dbType == SqlDbType.Image && maxLength != Max) throw new ArgumentOutOfRangeException(nameof(maxLength));
    }

    public SqlMetaData(string name, SqlDbType dbType, byte precision, byte scale)
        : this(name, dbType, Max, precision, scale, 0, SqlCompareOptions.None, null)
    {
        if (dbType != SqlDbType.Decimal) throw new ArgumentException("Expected Decimal.", nameof(dbType));
    }

    public SqlMetaData(string name, SqlDbType dbType, long maxLength, long locale, SqlCompareOptions compareOptions)
        : this(name, dbType, maxLength, 18, 0, locale, compareOptions, null)
    {
        if (!Text(dbType)) throw new ArgumentException("Expected a text type.", nameof(dbType));
    }

    public SqlMetaData(string name, SqlDbType dbType, long maxLength, byte precision, byte scale,
        long localeId, SqlCompareOptions compareOptions, Type? userDefinedType)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (name.Length > 128) throw new ArgumentException("Column name exceeds 128 characters.", nameof(name));
        Name = name;
        SqlDbType = dbType;
        if (Sized(dbType))
        {
            long limit = dbType is SqlDbType.NChar or SqlDbType.NVarChar ? 4000 : 8000;
            bool variable = dbType is SqlDbType.NVarChar or SqlDbType.VarChar or SqlDbType.VarBinary;
            if (maxLength > limit || maxLength < (variable ? Max : 0)) throw new ArgumentException("Invalid length.", nameof(maxLength));
        }
        if (Text(dbType))
        {
            if (!Sized(dbType) && maxLength != Max) throw new ArgumentException("Invalid length.", nameof(maxLength));
            if (compareOptions != SqlCompareOptions.BinarySort &&
                (compareOptions & ~(DefaultComparison | SqlCompareOptions.IgnoreNonSpace)) != 0)
                throw new ArgumentOutOfRangeException(nameof(compareOptions));
            LocaleId = localeId;
            CompareOptions = compareOptions;
        }
        if (dbType == SqlDbType.Decimal && (precision is < 1 or > 38 || scale > precision))
            throw new ArgumentException("Invalid decimal precision or scale.");

        (DbType type, long length, int digits, int places) = dbType switch
        {
            SqlDbType.TinyInt => (DbType.Byte, 1, 3, 0),
            SqlDbType.SmallInt => (DbType.Int16, 2, 5, 0),
            SqlDbType.Int => (DbType.Int32, 4, 10, 0),
            SqlDbType.BigInt => (DbType.Int64, 8, 19, 0),
            SqlDbType.Real => (DbType.Single, 4, 24, 0),
            SqlDbType.Float => (DbType.Double, 8, 53, 0),
            SqlDbType.Bit => (DbType.Boolean, 1, 1, 0),
            SqlDbType.DateTime => (DbType.DateTime, 8, 23, 3),
            SqlDbType.SmallDateTime => (DbType.DateTime, 4, 16, 0),
            SqlDbType.Money => (DbType.Currency, 8, 19, 4),
            SqlDbType.SmallMoney => (DbType.Currency, 4, 10, 4),
            SqlDbType.UniqueIdentifier => (DbType.Guid, 16, 0, 0),
            SqlDbType.Timestamp => (DbType.Binary, 8, 0, 0),
            SqlDbType.Variant => (DbType.Object, 8016, 0, 0),
            SqlDbType.Image => (DbType.Binary, Max, 0, 0),
            SqlDbType.Binary or SqlDbType.VarBinary => (DbType.Binary, maxLength, 0, 0),
            SqlDbType.Char or SqlDbType.VarChar or SqlDbType.Text => (DbType.AnsiString, maxLength, 0, 0),
            SqlDbType.NChar or SqlDbType.NVarChar or SqlDbType.NText => (DbType.String, maxLength, 0, 0),
            SqlDbType.Decimal => (DbType.Decimal, precision switch { <= 9 => 5, <= 19 => 9, <= 28 => 13, _ => 17 },
                (int)precision, (int)scale),
            _ => throw new ArgumentException("Unsupported SQL type.", nameof(dbType))
        };
        DbType = type;
        MaxLength = length;
        Precision = (byte)digits;
        Scale = (byte)places;
    }

    internal static SqlMetaData From(DataColumn field)
    {
        var c = (Column)field.ExtendedProperties["Column"]!;
        var type = new SqlCeType(c.Code).SqlDbType;
        long length = c.Long ? Max : c.Code is CeType.NChar or CeType.NVarChar ? c.Size / 2 : c.Size;
        return new(field.ColumnName, type, length, c.Precision, c.Scale, 0, SqlCompareOptions.None, null);
    }

    static T Require<T>(T value, bool valid) => valid ? value : throw new ArgumentException("Invalid type.");
    public bool Adjust(bool value) => Require(value, SqlDbType == SqlDbType.Bit);
    public byte Adjust(byte value) => Require(value, SqlDbType == SqlDbType.TinyInt);
    public short Adjust(short value) => Require(value, SqlDbType == SqlDbType.SmallInt);
    public int Adjust(int value) => Require(value, SqlDbType == SqlDbType.Int);
    public long Adjust(long value) => Require(value, SqlDbType == SqlDbType.BigInt);
    public float Adjust(float value) => Require(value, SqlDbType == SqlDbType.Real);
    public double Adjust(double value) => Require(value, SqlDbType == SqlDbType.Float);
    public Guid Adjust(Guid value) => Require(value, SqlDbType == SqlDbType.UniqueIdentifier);
    public char Adjust(char value) => Require(value, Text(SqlDbType) && MaxLength != 0 &&
        (MaxLength == 1 || SqlDbType is not (SqlDbType.Char or SqlDbType.NChar)));

    public DateTime Adjust(DateTime value)
    {
        if (SqlDbType == SqlDbType.SmallDateTime)
            return Require(value, value >= new DateTime(1899, 12, 31, 23, 59, 30) &&
                value < new DateTime(2079, 6, 6, 23, 59, 30));
        return Require(value, SqlDbType == SqlDbType.DateTime);
    }

    public decimal Adjust(decimal value) => SqlDbType switch
    {
        SqlDbType.Decimal => Adjust(new SqlDecimal(value)).Value,
        SqlDbType.Money => value,
        SqlDbType.SmallMoney => Require(value, value is >= -214748.3648m and <= 214748.3647m),
        _ => throw new ArgumentException("Invalid type.")
    };

    public string? Adjust(string? value)
    {
        Require(value, Text(SqlDbType));
        if (value == null || MaxLength == Max) return value;
        if (value.Length > MaxLength) return value[..(int)MaxLength];
        return SqlDbType is SqlDbType.Char or SqlDbType.NChar ? value.PadRight((int)MaxLength) : value;
    }

    public char[]? Adjust(char[]? value) => Adjust(value == null ? null : new string(value))?.ToCharArray();

    public byte[]? Adjust(byte[]? value)
    {
        Require(value, DbType == DbType.Binary);
        if (value != null && MaxLength != Max && (value.Length > MaxLength || SqlDbType is SqlDbType.Binary or SqlDbType.Timestamp))
            Array.Resize(ref value, (int)MaxLength);
        return value;
    }

    public SqlDecimal Adjust(SqlDecimal value)
    {
        Require(value, SqlDbType == SqlDbType.Decimal);
        return value.IsNull ? value : SqlDecimal.ConvertToPrecScale(value, Precision, Scale);
    }

    public SqlString Adjust(SqlString value) => value.IsNull ? value : new SqlString(Adjust(value.Value));
    public SqlBinary Adjust(SqlBinary value) => value.IsNull ? value : new SqlBinary(Adjust(value.Value));
    public SqlChars Adjust(SqlChars value) => value.IsNull ? value : new SqlChars(Adjust(value.Value));
    public SqlBytes Adjust(SqlBytes value) => value.IsNull ? value : new SqlBytes(Adjust(value.Value));
    public SqlByte Adjust(SqlByte value) => value.IsNull ? value : new SqlByte(Adjust(value.Value));
    public SqlInt16 Adjust(SqlInt16 value) => value.IsNull ? value : new SqlInt16(Adjust(value.Value));
    public SqlInt32 Adjust(SqlInt32 value) => value.IsNull ? value : new SqlInt32(Adjust(value.Value));
    public SqlInt64 Adjust(SqlInt64 value) => value.IsNull ? value : new SqlInt64(Adjust(value.Value));
    public SqlSingle Adjust(SqlSingle value) => value.IsNull ? value : new SqlSingle(Adjust(value.Value));
    public SqlDouble Adjust(SqlDouble value) => value.IsNull ? value : new SqlDouble(Adjust(value.Value));
    public SqlMoney Adjust(SqlMoney value) => value.IsNull ? value : new SqlMoney(Adjust(value.Value));
    public SqlDateTime Adjust(SqlDateTime value) => value.IsNull ? value : new SqlDateTime(Adjust(value.Value));
    public SqlBoolean Adjust(SqlBoolean value) => value.IsNull ? value : new SqlBoolean(Adjust(value.Value));
    public SqlGuid Adjust(SqlGuid value) => value.IsNull ? value : new SqlGuid(Adjust(value.Value));

    public object? Adjust(object? value) => value switch
    {
        null or DBNull => value,
        bool v => Adjust(v),
        byte v => Adjust(v),
        short v => Adjust(v),
        int v => Adjust(v),
        long v => Adjust(v),
        float v => Adjust(v),
        double v => Adjust(v),
        decimal v => Adjust(v),
        DateTime v => Adjust(v),
        Guid v => Adjust(v),
        char v => Adjust(v),
        string v => Adjust(v),
        char[] v => Adjust(v),
        byte[] v => Adjust(v),
        SqlByte v => Adjust(v),
        SqlInt16 v => Adjust(v),
        SqlInt32 v => Adjust(v),
        SqlInt64 v => Adjust(v),
        SqlSingle v => Adjust(v),
        SqlDouble v => Adjust(v),
        SqlMoney v => Adjust(v),
        SqlDecimal v => Adjust(v),
        SqlDateTime v => Adjust(v),
        SqlBoolean v => Adjust(v),
        SqlGuid v => Adjust(v),
        SqlString v => Adjust(v),
        SqlBinary v => Adjust(v),
        SqlBytes v => Adjust(v),
        SqlChars v => Adjust(v),
        _ => throw new ArgumentException("Invalid type.")
    };
}
