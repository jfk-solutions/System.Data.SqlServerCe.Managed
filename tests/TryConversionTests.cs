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
        Expect("TRY_CAST('abc' AS uniqueidentifier)", DBNull.Value);
        Expect("TRY_CONVERT(datetime, 'not a date', 101)", DBNull.Value);
        Expect("TRY_CONVERT(datetime, '12/31/2024', 101)", new DateTime(2024, 12, 31));
        Expect("TRY_CONVERT(datetime, '2024-12-31', 112)", DBNull.Value);
        Expect("TRY_CONVERT(datetime, '20241231', 112)", new DateTime(2024, 12, 31));
        Expect("TRY_CAST('500101' AS datetime)", new DateTime(1950, 1, 1));
        Expect("TRY_CAST(NULL AS bigint)", DBNull.Value);
        Expect("TRY_CONVERT(int, '2', NULL)", DBNull.Value);
        Expect("TRY_CAST('1000' AS numeric(3,0))", DBNull.Value);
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
