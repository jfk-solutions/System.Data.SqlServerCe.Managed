using System;
using System.Data.SqlServerCe;

public static class MoneyColumnWriteTests
{
    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            const string targets = "T tinyint, S smallint, I int, L bigint, B bit, N numeric(12,2)";
            Execute(db, "CREATE TABLE MoneySrc (M money, " + targets + ")");
            Execute(db, "CREATE TABLE MoneyDst (" + targets + ")");

            // tinyint rejects even the smallest negative amount before rounding.
            Check(db, "0", 0, 0, 0, 0, false, 0m);
            Check(db, "0.0001", 0, 0, 0, 0, true, 0m);
            Check(db, "-0.0001", null, 0, 0, 0, true, 0m);
            Check(db, "-0.9999", null, -1, -1, -1, true, -0.99m);

            // bigint rounds ties away from zero. The smaller integers prefer even.
            Check(db, "0.5", 0, 0, 0, 1, true, 0.5m);
            Check(db, "-0.5", null, 0, 0, -1, true, -0.5m);
            Check(db, "1.5", 2, 2, 2, 2, true, 1.5m);
            Check(db, "-1.5", null, -2, -2, -2, true, -1.5m);
            Check(db, "2.5", 2, 2, 2, 3, true, 2.5m);
            Check(db, "-2.5", null, -2, -2, -3, true, -2.5m);

            // numeric drops excess fractional digits even at a midpoint.
            Check(db, "1.225", 1, 1, 1, 1, true, 1.22m);
            Check(db, "-1.225", null, -1, -1, -1, true, -1.22m);
            Check(db, "1.235", 1, 1, 1, 1, true, 1.23m);
            Check(db, "-1.235", null, -1, -1, -1, true, -1.23m);
            Check(db, "255.4999", 255, 255, 255, 255, true, 255.49m);
            Check(db, "255.5", null, 256, 256, 256, true, 255.5m);
            Check(db, "32767.5", null, null, 32768, 32768, true, 32767.5m);
            Check(db, "-32768.5", null, short.MinValue, -32768, -32769, true, -32768.5m);
            Check(db, "2147483647.5", null, null, null, 2147483648L, true, 2147483647.5m);
            Check(db, "-2147483648.5", null, null, int.MinValue, -2147483649L, true, -2147483648.5m);
            Check(db, "9999999999.995", null, null, null, 10000000000L, true, 9999999999.99m);
            Check(db, "922337203685477.5807", null, null, null, 922337203685478L, true, null);
            Check(db, "-922337203685477.5808", null, null, null, -922337203685478L, true, null);
            Execute(db, "DROP TABLE MoneyDst");
            Execute(db, "DROP TABLE MoneySrc");
            Formats(db);
        }
    }

    private static void Formats(SqlCeConnection db)
    {
        Execute(db, "CREATE TABLE MoneyFormats (M money, C nchar(6), V nvarchar(3), D datetime, " +
            "B binary(4), T ntext, X image, G uniqueidentifier)");
        Execute(db, "INSERT MoneyFormats(M) VALUES ('-0.0001')");
        using (var q = new SqlCeCommand("SELECT CAST(M AS nchar(6)),CAST(M AS nvarchar(3))," +
            "CONVERT(nvarchar(8),M,1),CONVERT(nvarchar(8),M,2) FROM MoneyFormats", db))
        using (var r = q.ExecuteReader())
        {
            if (!r.Read() || r.GetString(0) != " -0.00" || r.GetString(1) != "" ||
                r.GetString(2) != "-0.00" || r.GetString(3) != "-0.0001")
                throw new Exception("Unexpected money text format.");
        }
        foreach (bool parameter in new[] { false, true })
        foreach (bool update in new[] { false, true })
        foreach (string column in new[] { "C", "V", "D", "B", "T", "X", "G" })
        using (var tx = db.BeginTransaction())
        using (var cmd = new SqlCeCommand("", db, tx))
        {
            string source = parameter ? "@p" : "M";
            if (parameter) cmd.Parameters.Add("@p", System.Data.SqlDbType.Money).Value = -0.0001m;
            cmd.CommandText = update ? "UPDATE MoneyFormats SET " + column + "=" + source :
                "INSERT MoneyFormats(" + column + ") " + (parameter ? "VALUES (@p)" : "SELECT M FROM MoneyFormats");
            bool unsupported = column == "T" || column == "X" || column == "G";
            try
            {
                if (cmd.ExecuteNonQuery() != 1 || unsupported || column == "V")
                    throw new Exception("Unexpected write for " + cmd.CommandText);
            }
            catch (SqlCeException e)
            {
                if (unsupported ? e.NativeError != 25947 || e.HResult != (update ? -2147467259 : -2147217891)
                    : column != "V" || e.NativeError != 0 || e.HResult != -2147467259) throw;
                continue;
            }
            cmd.Parameters.Clear();
            cmd.CommandText = "SELECT " + column + " FROM MoneyFormats WHERE " + column + " IS NOT NULL";
            var value = cmd.ExecuteScalar();
            if (column == "C" && !object.Equals(value, " -0.00") ||
                column == "D" && !object.Equals(value, new DateTime(1899, 12, 31, 23, 59, 51, 357)) ||
                column == "B" && BitConverter.ToString((byte[])(value ?? DBNull.Value)) != "FF-FF-FF-FF")
                throw new Exception("Unexpected " + column + " value for money write.");
            tx.Rollback();
        }
        Execute(db, "DROP TABLE MoneyFormats");
    }

    private static void Execute(SqlCeConnection db, string sql)
    {
        using (var cmd = new SqlCeCommand(sql, db))
            cmd.ExecuteNonQuery();
    }

    // Missing expected values indicate rejected conversions.
    private static void Check(SqlCeConnection db, string value, byte? tiny, short? small, int? integer,
        long big, bool bit, decimal? numeric)
    {
        Execute(db, "DELETE FROM MoneySrc");
        Execute(db, "INSERT INTO MoneySrc (M) VALUES (CAST('" + value + "' AS money))");
        CheckTarget<byte>(db, value, "T", tiny, value[0] == '-' ? 25953 : 25901);
        CheckTarget<short>(db, value, "S", small);
        CheckTarget<int>(db, value, "I", integer);
        CheckTarget<long>(db, value, "L", big);
        CheckTarget<bool>(db, value, "B", bit);
        CheckTarget<decimal>(db, value, "N", numeric);
    }

    private static void CheckTarget<T>(SqlCeConnection db, string value, string column,
        T? expected, int error = 25901) where T : struct
    {
        foreach (bool update in new[] { false, true })
        using (var tx = db.BeginTransaction())
        using (var cmd = new SqlCeCommand("", db, tx))
        {
            string sql = update ? "UPDATE MoneySrc SET " + column + "=M" :
                "INSERT INTO MoneyDst (" + column + ") SELECT M FROM MoneySrc";
            cmd.CommandText = sql;
            try
            {
                if (cmd.ExecuteNonQuery() != 1 || !expected.HasValue)
                    throw new Exception(sql + " unexpected write for " + value);
            }
            catch (SqlCeException ex)
            {
                if (expected.HasValue || ex.NativeError != error || ex.HResult != -2147217900)
                    throw;
                tx.Rollback();
                continue;
            }
            cmd.CommandText = "SELECT " + column + " FROM " + (update ? "MoneySrc" : "MoneyDst");
            var actual = cmd.ExecuteScalar();
            if (!object.Equals(expected.Value, actual))
                throw new Exception(sql + " for " + value + " expected " + expected + ", got " + actual);
            tx.Rollback();
        }
    }
}
