using System;
using System.Data.SqlServerCe;

public static class TryConversionTests
{
    public static void Run(string connectionString)
    {
        using var db = new SqlCeConnection(connectionString);
        db.Open();
        using var q = db.CreateCommand();
        void Expect(string expression, object value)
        {
            q.CommandText = "SELECT " + expression;
            var actual = q.ExecuteScalar();
            if (!Equals(value, actual)) throw new Exception(expression + " returned " + actual);
        }
        Expect("TRY_CAST('42' AS int)", 42);
        Expect("TRY_CAST('x' AS int)", DBNull.Value);
        Expect("TRY_CONVERT(int, '2147483648')", DBNull.Value);
        Expect("TRY_CONVERT(tinyint, -1)", DBNull.Value);
        Expect("TRY_CAST('-1' AS tinyint)", DBNull.Value);
        Expect("TRY_CAST('-1' AS bit)", DBNull.Value);
        Expect("TRY_CONVERT(bit, '9223372036854775808')", true);
        Expect("TRY_CAST('1e2' AS int)", 100);
        Expect("TRY_CAST('1e2' AS bigint)", DBNull.Value);
        Expect("TRY_CAST('25e-1' AS smallint)", (short)2);
        Expect("TRY_CAST('NaN' AS float)", DBNull.Value);
        Expect("TRY_CONVERT(real, '1e39')", DBNull.Value);
        Expect("TRY_CAST('1D-3' AS float)", 0.001d);
        Expect("TRY_CAST('1.0000000596046448' AS real)", 1f);
        q.CommandText = "SELECT CAST('-0' AS real) AS R, CAST('-0' AS float) AS F";
        using (var reader = q.ExecuteReader())
        {
            var schema = reader.GetSchemaTable()!;
            if (reader.GetFieldType(0) != typeof(float) || reader.GetFieldType(1) != typeof(double) ||
                !Equals(schema.Rows[0]["DataType"], typeof(float)) || !Equals(schema.Rows[1]["DataType"], typeof(double)) ||
                !reader.Read() || BitConverter.SingleToInt32Bits(reader.GetFloat(0)) != int.MinValue ||
                BitConverter.DoubleToInt64Bits(reader.GetDouble(1)) != long.MinValue)
                throw new Exception("Floating-point metadata or negative zero changed.");
        }
        q.CommandText = "SELECT CAST(1 AS bigint)/CAST(1.23 AS numeric(12,2)) AS Ratio";
        using (var reader = q.ExecuteReader())
        {
            var schema = reader.GetSchemaTable()!.Rows[0];
            if (!reader.Read()) throw new Exception("Missing ratio");
            var ratio = reader.GetSqlDecimal(0);
            if ((short)schema["NumericPrecision"] != 38 || (short)schema["NumericScale"] != 16 ||
                ratio.Precision != 9 || ratio.Scale != 6 || ratio.Value != 0.813008m || reader.GetDecimal(0) != ratio.Value)
                throw new Exception("Mixed bigint arithmetic lost its runtime precision.");
        }
        Expect("TRY_CAST('abc' AS uniqueidentifier)", DBNull.Value);
        Expect("TRY_CONVERT(datetime, 'not a date', 101)", DBNull.Value);
        Expect("TRY_CONVERT(datetime, '12/31/2024', 101)", new DateTime(2024, 12, 31));
        Expect("TRY_CONVERT(datetime, '2024-12-31', 112)", DBNull.Value);
        Expect("TRY_CONVERT(datetime, '20241231', 112)", new DateTime(2024, 12, 31));
        Expect("TRY_CAST('500101' AS datetime)", new DateTime(1950, 1, 1));
        Expect("TRY_CAST(NULL AS bigint)", DBNull.Value);
        Expect("TRY_CONVERT(datetime, CAST(2958464 AS money))", DBNull.Value);
        Expect("TRY_CONVERT(int, '2', NULL)", DBNull.Value);
        Expect("TRY_CONVERT(nvarchar(50), 23, 'bad')", DBNull.Value);
        Expect("TRY_CONVERT(datetime, '29/02/2024', CAST(103.9 AS numeric(38,30)))", new DateTime(2024, 2, 29));
        Expect("TRY_CONVERT(nvarchar(50), 23, CAST(2147483648 AS numeric(38,0)))", DBNull.Value);
        Expect("TRY_CAST('1000' AS numeric(3,0))", DBNull.Value);
        Expect("TRY_CAST('9.995' AS numeric(3,2))", DBNull.Value);
        Expect("TRY_CAST('1.2349999999999999999999999999999999999' AS numeric(3,2))", 1.23m);
        Expect("TRY_CONVERT(numeric(18,9), '')", DBNull.Value);
        Expect("TRY_CONVERT(numeric(38,0), '1,234')", DBNull.Value);
        q.Parameters.AddWithValue("@p", "invalid");
        Expect("TRY_CAST(@p AS int)", DBNull.Value);
        q.Parameters[0].Value = "13";
        Expect("TRY_CAST(@p AS int)", 13);
        q.Parameters.Clear();
        foreach (var (expression, code) in new[] { ("TRY_CAST(1 AS uniqueidentifier)", 25947),
            ("TRY_CAST(CAST('bad' AS int) AS int)", 26306), ("CAST('bad' AS int)", 26306) })
        {
            q.CommandText = "SELECT " + expression;
            try { q.ExecuteScalar(); throw new Exception("Suppressed error in " + expression); }
            catch (SqlCeException e) when (e.NativeError == code) { }
        }
    }
}
