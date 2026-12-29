using System;
using System.Data.SqlServerCe;

public static class FloatingMoneyWriteTests
{
    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            Execute(db, "CREATE TABLE FloatSrc (R real, F float, M money)");
            Execute(db, "CREATE TABLE FloatDst (M money)");

            // Both types store these midpoints exactly. The even neighbour wins.
            Check(db, "0", 0m, 0m);
            Check(db, "1e-30", 0m, 0m);
            Check(db, "0.03125", 0.0312m, 0.0312m);
            Check(db, "0.09375", 0.0938m, 0.0938m);

            // Other decimal midpoints land on opposite sides in binary32 and binary64.
            Check(db, "0.00005", 0m, 0.0001m);
            Check(db, "0.00015", 0.0002m, 0.0001m);
            Check(db, "0.00025", 0.0003m, 0.0003m);
            Check(db, "0.031249999999999997", 0.0312m, 0.0312m);
            Check(db, "0.03125000000000001", 0.0312m, 0.0313m);
            Check(db, "1.23445", 1.2344m, 1.2345m);
            Check(db, "1.23455", 1.2345m, 1.2346m);
            Check(db, "123456.789123", 123456.7891m, 123456.7891m);
            Check(db, "123456789012.3456", 123456790528m, 123456789012.3456m);
            Check(db, "123456789012345.67", 123456788103168m, 123456789012345.6719m);
            Check(db, "922337203685477.5", 922337180385280m, 922337203685477.5m);
            Check(db, "922337203685477.625", 922337180385280m, null);
            Check(db, "1000000000000000", null, null);

            Execute(db, "DROP TABLE FloatDst");
            Execute(db, "DROP TABLE FloatSrc");
        }
    }

    private static void Execute(SqlCeConnection db, string sql)
    {
        using (var cmd = new SqlCeCommand(sql, db))
            cmd.ExecuteNonQuery();
    }

    // A missing expected result denotes an overflow.
    private static void Check(SqlCeConnection db, string value, decimal? single, decimal? dbl)
    {
        foreach (bool negative in new[] { false, true })
        {
            string text = (negative ? "-" : "") + value;
            Execute(db, "DELETE FROM FloatSrc");
            Execute(db, "INSERT INTO FloatSrc (R, F) VALUES (CAST('" + text + "' AS real), CAST('" + text + "' AS float))");
            CheckColumn(db, "R", text, negative ? -single : single);
            CheckColumn(db, "F", text, negative ? -dbl : dbl);
        }
    }

    private static void CheckColumn(SqlCeConnection db, string column, string text, decimal? expected)
    {
        foreach (string expression in new[] { "CAST(" + column + " AS money)", "CONVERT(money," + column + ")" })
        using (var cmd = new SqlCeCommand("SELECT " + expression + " FROM FloatSrc", db))
        {
            try
            {
                var actual = cmd.ExecuteScalar();
                if (!expected.HasValue || !object.Equals(expected.Value, actual))
                    throw new Exception(expression + " for " + text + " returned " + actual);
            }
            catch (SqlCeException ex)
            {
                if (expected.HasValue || ex.NativeError != 25901 || ex.HResult != -2147467259)
                    throw;
            }
        }
        CheckWrite(db, text, expected, "INSERT INTO FloatDst (M) SELECT " + column + " FROM FloatSrc", "SELECT M FROM FloatDst");
        CheckWrite(db, text, expected, "UPDATE FloatSrc SET M=" + column, "SELECT M FROM FloatSrc");
        CheckWrite(db, text, expected, "ALTER TABLE FloatSrc ALTER COLUMN " + column + " money", "SELECT " + column + " FROM FloatSrc");
    }

    private static void CheckWrite(SqlCeConnection db, string text, decimal? expected, string sql, string read)
    {
        using (var tx = db.BeginTransaction())
        using (var cmd = new SqlCeCommand(sql, db, tx))
        {
            try
            {
                cmd.ExecuteNonQuery();
                if (!expected.HasValue)
                    throw new Exception(sql + " expected overflow for " + text);
            }
            catch (SqlCeException ex)
            {
                if (expected.HasValue || ex.NativeError != 25901 || ex.HResult != -2147217900)
                    throw;
                tx.Rollback();
                return;
            }
            cmd.CommandText = read;
            var actual = cmd.ExecuteScalar();
            if (!object.Equals(expected.Value, actual))
                throw new Exception(sql + " for " + text + " expected " + expected + ", got " + actual);
            tx.Rollback();
        }
    }
}
