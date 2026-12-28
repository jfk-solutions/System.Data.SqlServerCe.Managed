using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Data.SqlTypes;
using System.IO;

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

        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                QueryBinding(db);
                Project(db, 1.005m, 8, 2, 1.01m);
                Project(db, -1.005m, 8, 2, -1.01m);
                Project(db, 42, 8, 2, 42.00m);
                Project(db, DBNull.Value, 38, 0, DBNull.Value);
                Project(db, SqlDecimal.Null, 38, 0, DBNull.Value);
                try
                {
                    Project(db, 999999.995m, 8, 2, DBNull.Value);
                    throw new Exception("Accepted decimal overflow after rounding.");
                }
                catch (SqlCeException e)
                {
                    if (e.NativeError != 26306 || e.HResult != -2147467259) throw;
                }
            }
        }
        finally { File.Delete(path); }
    }

    static void QueryBinding(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT @p", db))
        {
            var p = q.Parameters.Add("@p", SqlDbType.Money);
            p.Value = 1.99999m;
            if (!Equals(q.ExecuteScalar(), 1.9999m)) throw new Exception("Currency binding.");
        }
        foreach (int size in new[] { 0, 5 })
        {
            using (var q = new SqlCeCommand("SELECT @p", db))
            {
                var p = q.Parameters.Add("@p", SqlDbType.NChar);
                p.Size = size;
                p.Value = "xy";
                if (!Equals(q.ExecuteScalar(), "xy".PadRight(size == 0 ? 4000 : size)))
                    throw new Exception("NChar padding.");
            }
            using (var q = new SqlCeCommand("SELECT @p", db))
            {
                var p = q.Parameters.Add("@p", SqlDbType.Binary);
                p.Size = size;
                p.Value = new byte[] { 1, 2 };
                var bytes = q.ExecuteScalar() as byte[];
                if (bytes == null || bytes.Length != (size == 0 ? 8000 : size) || bytes[0] != 1 || bytes[1] != 2 ||
                    bytes[2] != 0 || ((byte[])p.Value).Length != 2) throw new Exception("Binary padding.");
            }
        }
        using (var q = new SqlCeCommand("CREATE TABLE T (Id int NOT NULL PRIMARY KEY, V int)", db))
        {
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO T VALUES(1,1)";
            q.ExecuteNonQuery();
        }
        var previous = System.Threading.Thread.CurrentThread.CurrentCulture;
        try
        {
            System.Threading.Thread.CurrentThread.CurrentCulture = new System.Globalization.CultureInfo("de-DE");
            foreach (string sql in new[] { "SELECT @p", "SELECT V FROM T WHERE Id=@p",
                "SELECT V FROM T WHERE V=@p", "SELECT V FROM T WHERE Id>=@p AND Id<2" })
            using (var q = new SqlCeCommand(sql, db))
            {
                var p = q.Parameters.Add("@p", SqlDbType.Decimal);
                p.Precision = 6;
                p.Scale = 2;
                p.Value = "1,001";
                q.Prepare();
                if (!Equals(q.ExecuteScalar(), sql == "SELECT @p" ? (object)1m : 1))
                    throw new Exception("Decimal binding in " + sql);
                p.Value = "1.001";
                if (!Equals(q.ExecuteScalar(), sql == "SELECT @p" ? (object)1001m : null))
                    throw new Exception("Repeated decimal binding in " + sql);
                using (var bit = new SqlCeCommand(sql, db))
                {
                    p = bit.Parameters.Add("@p", SqlDbType.Bit);
                    p.Value = "1";
                    try
                    {
                        bit.ExecuteScalar();
                        throw new Exception("Accepted invalid bit in " + sql);
                    }
                    catch (FormatException) { }
                }
            }
        }
        finally { System.Threading.Thread.CurrentThread.CurrentCulture = previous; }
    }

    static void Project(SqlCeConnection db, object input, int precision, int scale, object expected)
    {
        using (var q = new SqlCeCommand("SELECT @p AS Amount", db))
        {
            var p = q.Parameters.Add("@p", SqlDbType.Decimal);
            p.Precision = 8;
            p.Scale = 2;
            p.Value = input;
            using (var r = q.ExecuteReader())
            {
                Check(p, 8, 2);
                var row = r.GetSchemaTable().Rows[0];
                if ((short)row["NumericPrecision"] != precision || (short)row["NumericScale"] != scale ||
                    !r.Read() || !Equals(r.GetValue(0), expected) ||
                    (expected != DBNull.Value && r.GetSqlDecimal(0).Scale != scale))
                    throw new Exception("Projected decimal metadata or value for " + input);
            }
        }
    }

    static void Check(SqlCeParameter p, int precision, int scale)
    {
        if (p.Precision != precision || p.Scale != scale)
            throw new Exception("Unexpected decimal metadata " + p.Precision + "," + p.Scale);
    }
}
