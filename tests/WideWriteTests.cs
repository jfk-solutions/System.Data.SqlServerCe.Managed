using System;
using System.Data.SqlServerCe;

public static class WideWriteTests
{
    private static readonly object Overflow = new object();

    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            Execute(db, "CREATE TABLE WideSrc (N6 numeric(20,6), N12 numeric(38,12), N28 numeric(38,28), " +
                "N29 numeric(38,29), N30 numeric(38,30), N38 numeric(38,38), N0 numeric(38,0), M money, I int, L bigint)");
            Execute(db, "CREATE TABLE WideDst (M money, I int, L bigint)");

            Check(db, 6, "1.23445", 1.2344m, 1, 1L);
            Check(db, 6, "-1.23455", -1.2346m, -1, -1L);
            Check(db, 30, "-1.23445", -1.2344m, -1, -1L);
            Check(db, 30, "2." + new string('9', 30), 3m, 2, 2L);
            Check(db, 30, "-0." + new string('9', 30), -1m, 0, 0L);
            Check(db, 30, "99999999." + new string('9', 30), 100000000m, 99999999, 99999999L);

            // A trailing 1 distinguishes a tie from a value just above it at the
            // 96-bit magnitude and scale 28 boundaries of the money conversion.
            string tail = new string('0', 22) + "1";
            Check(db, 28, "7.92265" + tail, 7.9227m, 7, 7L);
            Check(db, 28, "7.92285" + tail, 7.9228m, 7, 7L);
            Check(db, 28, "0.00005" + tail, 0.0001m, 0, 0L);
            Check(db, 29, "0.00005" + tail, 0m, 0, 0L);
            Check(db, 29, "0.00005" + new string('0', 14) + "1", 0.0001m, 0, 0L);
            Check(db, 29, "0.00005" + new string('0', 15) + "1", 0m, 0, 0L);
            Check(db, 30, "1.23445" + new string('0', 15) + "1", 1.2345m, 1, 1L);
            Check(db, 30, "1.23445" + new string('0', 16) + "1", 1.2344m, 1, 1L);
            Check(db, 38, "0.00005" + tail, 0.0001m, 0, 0L);

            Check(db, 12, "922337203685477.5807", 922337203685477.5807m, Overflow, 922337203685477L);
            Check(db, 12, "922337203685477.58075", Overflow, Overflow, 922337203685477L);
            Check(db, 12, "-922337203685477.58085", -922337203685477.5808m, Overflow, -922337203685477L);
            Check(db, 12, "-922337203685477.580851", Overflow, Overflow, -922337203685477L);
            Check(db, 12, "2147483647.999", 2147483647.999m, int.MaxValue, 2147483647L);
            Check(db, 12, "-2147483648.999", -2147483648.999m, int.MinValue, -2147483648L);
            Check(db, 12, "2147483648", 2147483648m, Overflow, 2147483648L);
            Check(db, 12, "9223372036854775807.999", Overflow, Overflow, long.MaxValue);
            Check(db, 12, "-9223372036854775808.99", Overflow, Overflow, long.MinValue);
            Check(db, 12, "9223372036854775808", Overflow, Overflow, Overflow);
            Check(db, 12, "-9223372036854775809", Overflow, Overflow, Overflow);
            Check(db, 0, new string('9', 38), Overflow, Overflow, Overflow);
            Execute(db, "DROP TABLE WideDst");
            Execute(db, "DROP TABLE WideSrc");
        }
    }

    private static void Execute(SqlCeConnection db, string sql)
    {
        using (var cmd = new SqlCeCommand(sql, db))
            cmd.ExecuteNonQuery();
    }

    private static void Check(SqlCeConnection db, int scale, string value, object money, object integer, object big)
    {
        string source = "N" + scale;
        string type = "numeric(" + (scale == 6 ? 20 : 38) + "," + scale + ")";
        Execute(db, "DELETE FROM WideSrc");
        Execute(db, "INSERT INTO WideSrc (" + source + ") VALUES (CAST('" + value + "' AS " + type + "))");
        CheckTarget(db, source, value, "M", money);
        CheckTarget(db, source, value, "I", integer);
        CheckTarget(db, source, value, "L", big);
    }

    private static void CheckTarget(SqlCeConnection db, string source, string value, string column, object expected)
    {
        foreach (bool update in new[] { false, true })
        using (var tx = db.BeginTransaction())
        using (var cmd = new SqlCeCommand("", db, tx))
        {
            string sql = update ? "UPDATE WideSrc SET " + column + "=" + source :
                "INSERT INTO WideDst (" + column + ") SELECT " + source + " FROM WideSrc";
            cmd.CommandText = sql;
            try
            {
                if (cmd.ExecuteNonQuery() != 1 || expected == Overflow)
                    throw new Exception(sql + " unexpected write for " + value);
            }
            catch (SqlCeException ex)
            {
                if (expected != Overflow || ex.NativeError != 25901 || ex.HResult != -2147217900)
                    throw;
                tx.Rollback();
                continue;
            }
            cmd.CommandText = "SELECT " + column + " FROM " + (update ? "WideSrc" : "WideDst");
            var actual = cmd.ExecuteScalar();
            if (!object.Equals(expected, actual))
                throw new Exception(sql + " for " + value + " expected " + expected + ", got " + actual);
            tx.Rollback();
        }
    }
}
