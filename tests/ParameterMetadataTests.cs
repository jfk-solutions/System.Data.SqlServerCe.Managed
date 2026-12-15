using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Data.SqlTypes;

public static class ParameterMetadataTests
{
    enum Code : ushort { Item = 42 }

    public static void Run()
    {
        object[] values = { (sbyte)3, (ushort)3, 3U, 3UL, Code.Item, TypeCode.String };
        DbType[] types = { DbType.SByte, DbType.UInt16, DbType.UInt32, DbType.UInt64, DbType.UInt16, DbType.Int32 };
        SqlDbType[] sql = { SqlDbType.TinyInt, SqlDbType.SmallInt, SqlDbType.Int, SqlDbType.BigInt,
            SqlDbType.SmallInt, SqlDbType.Int };
        for (int i = 0; i < values.Length; i++)
        {
            var p = new SqlCeParameter("p", values[i]);
            if (p.DbType != types[i] || p.SqlDbType != sql[i] || !Equals(p.Value, values[i]))
                throw new Exception("Inferred type for " + values[i].GetType());
            p.DbType = types[i];
            p.Value = DBNull.Value;
            if (p.DbType != types[i] || p.SqlDbType != sql[i]) throw new Exception("Explicit type " + types[i]);
            p.SqlDbType = SqlDbType.Int;
            if (p.DbType != (sql[i] == SqlDbType.Int ? types[i] : DbType.Int32))
                throw new Exception("Unexpected DbType after SqlDbType assignment.");
        }

        var number = new SqlCeParameter("n", SqlDbType.Decimal);
        number.Value = 123.450m;
        Check(number, 6, 3);
        number.Value = SqlDecimal.Null;
        Check(number, 0, 0);
        number.Precision = 8;
        number.Value = 2.1m;
        Check(number, 8, 1);
        number.Scale = 3;
        number.Value = 7;
        Check(number, 8, 3);
        number.ResetDbType();
        Check(number, 8, 3);

        var inferred = new SqlCeParameter("p", 123.450m);
        inferred.ResetDbType();
        Check(inferred, 0, 0);
        var configured = new SqlCeParameter { Precision = 8, Scale = 3, Value = 2.1m };
        Check(configured, 8, 3);
    }

    static void Check(SqlCeParameter p, int precision, int scale)
    {
        if (p.Precision != precision || p.Scale != scale)
            throw new Exception("Unexpected decimal metadata " + p.Precision + "," + p.Scale);
    }
}
