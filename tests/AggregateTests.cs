using System;
using System.Data.SqlServerCe;

// Compiled unchanged against both providers.
public static class AggregateTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Error(SqlCeCommand command, string sql, int code)
    {
        command.CommandText = sql;
        try { command.ExecuteScalar(); }
        catch (SqlCeException e) { if (e.NativeError == code) return; throw; }
        throw new Exception("Expected error " + code + " for " + sql);
    }

    static void CheckRecovery(SqlCeCommand q, string sql, int[] errors, params object[] expected)
    {
        q.CommandText = sql;
        using (var r = q.ExecuteReader())
        {
            foreach (var code in errors)
            {
                try { r.Read(); throw new Exception("Missing input error for " + sql); }
                catch (SqlCeException e)
                {
                    Check(e.NativeError == code && e.HResult == (code == 26306 ? -2147217900 : -2147467259),
                        "Unexpected input error for " + sql + " " + e);
                }
            }
            Check(r.Read() && r.FieldCount == expected.Length, "Missing aggregate after errors for " + sql);
            for (int i = 0; i < expected.Length; i++)
                Check(Equals(r[i], expected[i]), sql + " column " + i + " returned " + r[i]);
            Check(!r.Read(), "Extra aggregate row for " + sql);
        }
        if (errors.Length == 0) return;
        foreach (var options in new[] { ResultSetOptions.None, ResultSetOptions.Scrollable })
        {
            try { q.ExecuteResultSet(options).Dispose(); throw new Exception("Missing cursor error for " + sql); }
            catch (SqlCeException e) { Check(e.NativeError == errors[0], "Wrong cursor error for " + sql); }
        }
    }

    static void CheckInputErrors(SqlCeCommand q)
    {
        const string input = " FROM (SELECT 1 AS id,1 AS v UNION ALL SELECT 2 AS id,'bad' AS v " +
            "UNION ALL SELECT 3 AS id,'3' AS v) d";
        int[] conversion = { 26306 };
        CheckRecovery(q, "SELECT COUNT(*),SUM(d.v+1),AVG(d.v*2),MIN(-d.v),MAX(ABS(d.v))" + input,
            conversion, 2, 6, 4, -3, 3);
        CheckRecovery(q, "SELECT SUM(d.v+d.id),COUNT(d.v+1),SUM(CAST(d.v AS bigint))" + input,
            conversion, 8, 2, 4L);
        CheckRecovery(q, "SELECT COUNT(*),AVG(CASE WHEN d.id=2 THEN 0 ELSE d.v END)" + input,
            new int[0], 3, 1);
        CheckRecovery(q, "SELECT COUNT(*),AVG(CASE WHEN d.id=1 THEN 0 ELSE d.v END)" + input,
            conversion, 2, 1);
        CheckRecovery(q, "SELECT COUNT(*),SUM(d.v+1)" + input + " WHERE d.id=2", conversion, 0, DBNull.Value);
        CheckRecovery(q, "SELECT COUNT(*),SUM(d.v*1000000000)" + input, new[] { 26306, 25901 }, 1, 1000000000);

        q.CommandText = "CREATE TABLE OverflowInputs (Id int, V int)";
        q.ExecuteNonQuery();
        foreach (var values in new[] { "1,2147483647", "2,1", "3,-1" })
        {
            q.CommandText = "INSERT INTO OverflowInputs VALUES (" + values + ")";
            q.ExecuteNonQuery();
        }
        // The middle value overflows the running total. Neither the earlier
        // count nor the later minimum may include the rejected row.
        CheckRecovery(q, "SELECT COUNT(*),SUM(Id),SUM(V),AVG(V),MIN(ABS(Id-2)) FROM OverflowInputs",
            new[] { 25901 }, 2, 4, 2147483646, 1073741823, 1);
        CheckRecovery(q, "SELECT SUM(V),COUNT(*) FROM OverflowInputs", new[] { 25901 }, 2147483646, 2);
        CheckRecovery(q, "SELECT COUNT(*),SUM(1/(Id-2)) FROM OverflowInputs", new[] { 25901 }, 2, 0);
        CheckRecovery(q, "SELECT COUNT(*),SUM(V/0) FROM OverflowInputs",
            new[] { 25901, 25901, 25901 }, 0, DBNull.Value);
        q.CommandText = "CREATE TABLE RestartInputs (G int, V int)";
        q.ExecuteNonQuery();
        foreach (var value in new[] { 5, 2, 0, 1, 0, 4 })
        {
            q.CommandText = "INSERT INTO RestartInputs VALUES (1," + value + ")";
            q.ExecuteNonQuery();
        }
        const string restart = "SELECT COUNT(*),SUM(V),AVG(V),MIN(V),MAX(V),SUM(10/V) FROM RestartInputs";
        foreach (var suffix in new[] { "", " GROUP BY G" })
            CheckRecovery(q, restart + suffix, new[] { 25901, 25901 }, 2, 9, 4, 4, 5, 4);
        CheckRecovery(q, "SELECT COUNT(*),SUM(d.v) FROM (SELECT 1 AS v UNION ALL SELECT '2' AS v " +
            "UNION ALL SELECT 'bad' AS v UNION ALL SELECT '4' AS v) d", conversion, 2, 5);
        q.CommandText = "INSERT INTO RestartInputs VALUES (0,0)";
        q.ExecuteNonQuery();
        CheckRecovery(q, restart + " GROUP BY G", new[] { 25901, 25901, 25901 }, 2, 9, 4, 4, 5, 4);
    }

    static void CheckGroupErrors(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE GroupInputs (Id int, G int)";
        q.ExecuteNonQuery();
        foreach (var values in new[] { "1,4", "5,2", "0,2", "3,1", "2,2", "1,3" })
        {
            q.CommandText = "INSERT INTO GroupInputs VALUES (" + values + ")";
            q.ExecuteNonQuery();
        }
        const string sql = "SELECT G, SUM(10/Id), COUNT(*) FROM GroupInputs GROUP BY G";
        foreach (bool terminal in new[] { false, true })
        {
            if (terminal)
            {
                q.CommandText = "UPDATE GroupInputs SET Id=0 WHERE G=3";
                q.ExecuteNonQuery();
            }
            foreach (var order in new[] { "", " ORDER BY G" })
            foreach (int mode in new[] { 0, 1, 2 })
            {
                q.CommandText = sql + order;
                using (var r = mode == 0 ? q.ExecuteReader() :
                    q.ExecuteResultSet(mode == 1 ? ResultSetOptions.None : ResultSetOptions.Scrollable))
                {
                    Check(r.Read() && r.GetInt32(0) == 1 && r.GetInt32(1) == 3, "First group.");
                    CheckGroupError(r);
                    Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == 7 && r.GetInt32(2) == 2,
                        "Rejected input changed grouped totals.");
                    if (terminal)
                    {
                        CheckGroupError(r);
                        CheckGroupError(r);
                    }
                    else
                        Check(r.Read() && r.GetInt32(0) == 3 && r.Read() && r.GetInt32(0) == 4 && !r.Read(),
                            "Missing later groups.");
                }
            }
        }
        foreach (var suffix in new[] { " ORDER BY G DESC", " HAVING COUNT(*)>1" })
        {
            q.CommandText = sql + suffix;
            using (var r = q.ExecuteReader())
            {
                CheckGroupError(r);
                if (suffix.Contains("DESC")) CheckGroupError(r);
                else Check(r.Read() && r.GetInt32(0) == 2, "Missing group after HAVING.");
            }
        }
        q.CommandText = "UPDATE GroupInputs SET Id=1 WHERE G=3";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE INDEX IX_GroupInputs ON GroupInputs(G DESC)";
        q.ExecuteNonQuery();
        foreach (var order in new[] { "", " ORDER BY G DESC" })
        foreach (int mode in new[] { 0, 1, 2 })
        {
            q.CommandText = sql + order;
            using (var r = mode == 0 ? q.ExecuteReader() :
                q.ExecuteResultSet(mode == 1 ? ResultSetOptions.None : ResultSetOptions.Scrollable))
            {
                Check(r.Read() && r.GetInt32(0) == 4 && r.Read() && r.GetInt32(0) == 3,
                    "Descending index group order.");
                CheckGroupError(r);
                Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == 7 && r.GetInt32(2) == 2 &&
                    r.Read() && r.GetInt32(0) == 1 && !r.Read(), "Descending group recovery.");
            }
        }
    }

    static void CheckGroupError(SqlCeDataReader reader)
    {
        try { reader.Read(); }
        catch (SqlCeException e) { if (e.NativeError == 25901 && e.HResult == -2147467259) return; throw; }
        throw new Exception("Missing grouped arithmetic error.");
    }

    static void CheckCompositeGroups(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE GroupPairs (Id int, G int, OtherValue int)";
        q.ExecuteNonQuery();
        foreach (var values in new[] { "1,4,1", "5,2,5", "0,2,0", "3,1,3", "2,2,2", "1,3,1" })
        {
            q.CommandText = "INSERT INTO GroupPairs VALUES (" + values + ")";
            q.ExecuteNonQuery();
        }
        q.CommandText = "CREATE INDEX IX_Pairs ON GroupPairs(G DESC, Id)";
        q.ExecuteNonQuery();
        foreach (var keys in new[] { "G,Id", "Id,G" })
        foreach (var order in new[] { "", " ORDER BY G DESC,Id" })
        {
            q.CommandText = "SELECT G,Id FROM GroupPairs WHERE G>=2 GROUP BY " + keys + order;
            using (var r = q.ExecuteReader())
            {
                foreach (var pair in new[] { 41, 31, 20, 22, 25 })
                    Check(r.Read() && r.GetInt32(0) == pair / 10 && r.GetInt32(1) == pair % 10,
                        "Composite grouping order for " + q.CommandText);
                Check(!r.Read(), "Unexpected composite group.");
            }
        }
        const string grouped = "SELECT G,SUM(10/Id) FROM GroupPairs WHERE Id>=0 GROUP BY G ORDER BY G DESC";
        q.CommandText = grouped;
        using (var r = q.ExecuteResultSet(ResultSetOptions.Scrollable))
        {
            Check(r.Read() && r.GetInt32(0) == 4 && r.Read() && r.GetInt32(0) == 3, "Index prefix.");
            CheckGroupError(r);
            CheckGroupError(r);
        }
        q.CommandText = "DROP INDEX GroupPairs.IX_Pairs";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE INDEX IX_Pairs ON GroupPairs(Id DESC,G)";
        q.ExecuteNonQuery();
        foreach (var column in new[] { "Id", "OtherValue" })
        foreach (var filter in new[] { "", " WHERE Id>=0" })
        {
            q.CommandText = "SELECT G,SUM(10/" + column + ") FROM GroupPairs" + filter + " GROUP BY G";
            using (var r = q.ExecuteReader())
            {
                Check(r.Read() && r.GetInt32(0) == 1, "First sorted group.");
                CheckGroupError(r);
                int expected = column == "Id" || filter.Length != 0 ? 2 : 7;
                Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == expected, q.CommandText);
            }
        }
    }

    static void CheckCompetingIndexes(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE GroupChoices (Id int, G int)";
        q.ExecuteNonQuery();
        foreach (var values in new[] { "1,4", "5,2", "0,2", "3,1", "2,2", "1,3" })
        {
            q.CommandText = "INSERT INTO GroupChoices VALUES (" + values + ")";
            q.ExecuteNonQuery();
        }
        q.CommandText = "CREATE INDEX IX_Z ON GroupChoices(G)";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE INDEX IX_A ON GroupChoices(G DESC,Id)";
        q.ExecuteNonQuery();
        const string sum = "SELECT G,SUM(10/Id) FROM GroupChoices";
        q.CommandText = sum + " GROUP BY G";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 1, "First grouping index.");
            CheckGroupError(r);
            Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == 7, "Group recovery on first index.");
        }
        q.CommandText = sum + " WHERE G>=2 GROUP BY G";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 4 && r.Read() && r.GetInt32(0) == 3, "Competing range.");
            CheckGroupError(r);
            CheckGroupError(r);
        }
        q.CommandText = "DROP INDEX GroupChoices.IX_Z";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE INDEX IX_B ON GroupChoices(Id DESC,G)";
        q.ExecuteNonQuery();
        CheckRangeOrder(q, ">=0", 41, 31, 20, 22, 25, 13);
        CheckRangeOrder(q, ">0", 25, 13, 22, 31, 41);
        CheckRangeOrder(q, ">=1", 25, 13, 22, 31, 41);
        CheckRangeOrder(q, "<5", 41, 31, 20, 22, 13);
        CheckRangeOrder(q, "<=4", 13, 22, 31, 41, 20);
        CheckRangeOrder(q, " BETWEEN 1 AND 4", 13, 22, 31, 41);
    }

    // Each two-digit value represents a (G, Id) pair in fetch order.
    static void CheckRangeOrder(SqlCeCommand q, string bound, params int[] pairs)
    {
        q.CommandText = "SELECT G,Id FROM GroupChoices WHERE Id" + bound + " GROUP BY Id,G";
        foreach (int mode in new[] { 0, 1, 2 })
        {
            using (var r = mode == 0 ? q.ExecuteReader() :
                q.ExecuteResultSet(mode == 1 ? ResultSetOptions.None : ResultSetOptions.Scrollable))
            {
                foreach (int pair in pairs)
                    Check(r.Read() && r.GetInt32(0) == pair / 10 && r.GetInt32(1) == pair % 10, q.CommandText);
                Check(!r.Read(), "Unexpected row after " + q.CommandText);
            }
        }
    }

    static void CheckTypedRanges(SqlCeCommand q, string type, string prefix, string suffix)
    {
        q.CommandText = "CREATE TABLE TypedChoices (Id int, G " + type + ")";
        q.ExecuteNonQuery();
        foreach (var pair in new[] { 41, 25, 20, 13, 22, 31 })
        {
            q.CommandText = "INSERT INTO TypedChoices VALUES (" + pair % 10 + "," +
                prefix + pair / 10 + suffix + ")";
            q.ExecuteNonQuery();
        }
        q.CommandText = "CREATE INDEX IX_First ON TypedChoices(Id DESC,G)";
        q.ExecuteNonQuery();
        q.CommandText = "CREATE INDEX IX_Filter ON TypedChoices(G,Id DESC)";
        q.ExecuteNonQuery();
        foreach (int lower in new[] { 1, 2 })
        {
            q.CommandText = "SELECT Id,COUNT(*) FROM TypedChoices WHERE G>=" +
                prefix + lower + suffix + " GROUP BY Id,G";
            using (var r = q.ExecuteReader())
            {
                var ids = lower == 1 ? new[] { 5, 3, 2, 1, 1, 0 } : new[] { 5, 2, 0, 1, 1 };
                foreach (int id in ids)
                    Check(r.Read() && r.GetInt32(0) == id && r.GetInt32(1) == 1, type + " " + q.CommandText);
                Check(!r.Read(), "Extra group for " + type);
            }
        }
        q.CommandText = "DROP TABLE TypedChoices";
        q.ExecuteNonQuery();
    }

    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                CheckInputErrors(q);
                CheckGroupErrors(q);
                CheckCompositeGroups(q);
                CheckCompetingIndexes(q);
                CheckTypedRanges(q, "nvarchar(20)", "'T", "'");
                CheckTypedRanges(q, "nchar(6)", "'T", "'");
                CheckTypedRanges(q, "numeric(12,2)", "", ".25");
                CheckTypedRanges(q, "numeric(35,3)", "12345678901234567890123456789", ".125");
                CheckTypedRanges(q, "datetime", "'2024-01-0", "'");
                CheckTypedRanges(q, "varbinary(8)", "0x0", "");
                CheckTypedRanges(q, "real", "", ".25");
                CheckTypedRanges(q, "float", "", ".25");
                q.CommandText = "CREATE TABLE Totals (G nvarchar(10), I int, T tinyint, S smallint, B bigint," +
                    " N numeric(12,3), M money, R real, F float, L bit, D numeric(5,3), W numeric(30,8))";
                q.ExecuteNonQuery();
                foreach (int i in new[] { 1, 2, 2 })
                {
                    q.CommandText = "INSERT INTO Totals VALUES('a'," + i + "," + i + "," + i + "," + i +
                        "," + i + "," + i + "," + i + "," + i + ",1," + i + "," + i + ")";
                    q.ExecuteNonQuery();
                }
                q.CommandText = "INSERT INTO Totals (G,I) VALUES('b',NULL)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Totals (G,I) VALUES(NULL,-7)";
                q.ExecuteNonQuery();
                q.CommandText = "SELECT SUM(T), AVG(S), SUM(B), AVG(B), SUM(N), AVG(N), AVG(M), SUM(R), AVG(F)," +
                    " AVG(D), AVG(W), COUNT(*), COUNT(I), MIN(I), MAX(I) FROM Totals WHERE G IS NOT NULL";
                using (var r = q.ExecuteReader())
                {
                    Check(r.Read() && r.GetInt32(0) == 5 && r.GetInt32(1) == 1 && r.GetInt64(2) == 5 &&
                        r.GetInt64(3) == 1 && r.GetDecimal(4) == 5m && r.GetDecimal(5) == 1.666666666666666667m &&
                        r.GetDecimal(6) == 1.6666m && r.GetDouble(7) == 5 && Math.Abs(r.GetDouble(8) - 5.0 / 3) < 1e-15 &&
                        r.GetDecimal(9) == 1.666666666666m && r.GetDecimal(10) == 1.666667m &&
                        r.GetInt32(11) == 4 && r.GetInt32(12) == 3 && r.GetInt32(13) == 1 && r.GetInt32(14) == 2,
                        "Aggregate result type or value.");
                    var schema = r.GetSchemaTable();
                    Check(Convert.ToInt32(schema.Rows[5]["NumericPrecision"]) == 38 &&
                        Convert.ToInt32(schema.Rows[5]["NumericScale"]) == 18 &&
                        Convert.ToInt32(schema.Rows[9]["NumericPrecision"]) == 33 &&
                        Convert.ToInt32(schema.Rows[10]["NumericScale"]) == 6 &&
                        r.GetName(0) == "Column1" && !r.Read(), "Aggregate schema.");
                }
                q.CommandText = "SELECT SUM(I),AVG(I),COUNT(1) FROM Totals WHERE I>99";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.IsDBNull(0) && r.IsDBNull(1) && r.GetInt32(2) == 0 && !r.Read(),
                        "Empty input.");
                q.CommandText = "SELECT x.G, COUNT(*) AS C, SUM(x.I) AS Total FROM Totals x GROUP BY x.G " +
                    "HAVING (COUNT(*) >= @n OR MAX(x.I) IS NULL) ORDER BY C DESC";
                q.Parameters.AddWithValue("@n", 2);
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetString(0) == "a" && r.GetInt32(1) == 3 && r.GetInt32(2) == 5 &&
                        r.Read() && r.GetString(0) == "b" && r.GetInt32(1) == 1 && r.IsDBNull(2) && !r.Read(),
                        "Grouped HAVING and alias order.");
                q.Parameters.Clear();
                q.CommandText = "SELECT G, SUM(I) AS Total FROM Totals GROUP BY G ORDER BY Total DESC";
                using (var cursor = q.ExecuteResultSet(ResultSetOptions.Scrollable))
                    Check(cursor.Sensitivity == ResultSetSensitivity.Insensitive && cursor.ReadFirst() &&
                        cursor.GetInt32(1) == 5 && cursor.ReadLast() && cursor.IsDBNull(1), "Grouped cursor.");
                q.CommandText = "SELECT G,I FROM Totals GROUP BY G,I ORDER BY G,I";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.IsDBNull(0) && r.GetInt32(1) == -7 &&
                        r.Read() && r.GetInt32(1) == 1 && r.Read() && r.GetInt32(1) == 2 &&
                        r.Read() && r.IsDBNull(1) && !r.Read(), "Multiple grouping keys.");
                q.CommandText = "SELECT COUNT(*) FROM Totals WHERE G IN " +
                    "(SELECT G FROM Totals GROUP BY G HAVING SUM(I)>1)";
                Check(object.Equals(q.ExecuteScalar(), 3), "Grouped IN query.");
                q.CommandText = "SELECT COUNT(*) FROM Totals HAVING COUNT(*)>5";
                Check(q.ExecuteScalar() == null, "Implicit group HAVING.");
                q.CommandText = "SELECT TOP (1) G, SUM(2) AS Weight, AVG(-1), SUM(1.25), COUNT(NULL), MIN('abc')" +
                    " FROM Totals GROUP BY G HAVING COUNT(*) >= SUM(1) ORDER BY Weight DESC";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetString(0) == "a" && r.GetInt32(1) == 6 && r.GetInt32(2) == -1 &&
                        r.GetDecimal(3) == 3.75m && r.GetInt32(4) == 0 && r.GetString(5) == "abc" && !r.Read(),
                        "Constant aggregate arguments and TOP.");
                q.CommandText = "SELECT UPPER(G) AS Label, SUM(I*2)+1 AS Doubled, AVG(I+1), COUNT(I+1), " +
                    "MIN(LEN(G)), MAX(UPPER(G)), 1 FROM Totals GROUP BY G HAVING SUM(I*2)>8 ORDER BY Doubled DESC";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetString(0) == "A" && r.GetInt32(1) == 11 && r.GetInt32(2) == 2 &&
                        r.GetInt32(3) == 3 && r.GetInt32(4) == 1 && r.GetString(5) == "A" && r.GetInt32(6) == 1 &&
                        !r.Read(), "Expressions inside and around aggregate functions.");
                q.CommandText = "SELECT COUNT(I+1), SUM(COALESCE(I,0)), COALESCE(SUM(I),42) FROM Totals WHERE G='b'";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetInt32(0) == 0 && r.GetInt32(1) == 0 && r.GetInt32(2) == 42 &&
                        !r.Read(), "NULL expression input and aggregate fallback.");
                q.CommandText = "SELECT 1, COUNT(*), SUM(I*2)+1 FROM Totals WHERE I>99";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetInt32(0) == 1 && r.GetInt32(1) == 0 && r.IsDBNull(2) && !r.Read(),
                        "Scalar expressions on the empty group.");
                q.CommandText = "SELECT SUM(I)+COUNT(*) FROM Totals WHERE G='a' HAVING SUM(I)-COUNT(*)=2";
                Check(object.Equals(q.ExecuteScalar(), 8), "Arithmetic on multiple aggregates.");
                q.CommandText = "SELECT SUM(ALL I), COUNT(ALL I) FROM Totals";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetInt32(0) == -2 && r.GetInt32(1) == 4, "Explicit ALL aggregates.");
                q.CommandText = "SELECT I%2 AS Bucket, COUNT(*) AS C FROM Totals x GROUP BY (x.I%2) ORDER BY I%2";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.IsDBNull(0) && r.GetInt32(1) == 1 &&
                        r.Read() && r.GetInt32(0) == -1 && r.GetInt32(1) == 1 &&
                        r.Read() && r.GetInt32(0) == 0 && r.GetInt32(1) == 2 &&
                        r.Read() && r.GetInt32(0) == 1 && r.GetInt32(1) == 1 && !r.Read(),
                        "Qualified grouping expression with repeated and null values.");
                q.CommandText = "SELECT UPPER(t.G) AS Label, I%2 AS Bucket, SUM(I) AS Total FROM Totals t " +
                    "GROUP BY UPPER([G]), t.I%2 HAVING UPPER(G) = 'A' AND I%2 >= 0 ORDER BY Total DESC";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetString(0) == "A" && r.GetInt32(1) == 0 && r.GetInt32(2) == 4 &&
                        r.Read() && r.GetString(0) == "A" && r.GetInt32(1) == 1 && r.GetInt32(2) == 1 && !r.Read(),
                        "Multiple expression keys with HAVING.");
                q.CommandText = "SELECT COUNT(*) FROM Totals GROUP BY LEN(G) HAVING 1=LEN(G)";
                Check(object.Equals(q.ExecuteScalar(), 4), "Expression key on the right of HAVING.");
                q.CommandText = "SELECT I+1 AS K, COUNT(*) FROM Totals GROUP BY I,I ORDER BY K DESC";
                using (var r = q.ExecuteReader())
                    Check(r.Read() && r.GetInt32(0) == 3 && r.GetInt32(1) == 2, "Repeated column key.");
                Error(q, "SELECT I FROM Totals GROUP BY I%2", 25515);
                Error(q, "SELECT (I%2)+3 FROM Totals GROUP BY I%2", 25515);
                Error(q, "SELECT I+1 FROM Totals GROUP BY 1+I", 25515);
                Error(q, "SELECT COUNT(*) FROM Totals GROUP BY G HAVING I>1", 25517);
                Error(q, "SELECT COUNT(*) FROM Totals GROUP BY G ORDER BY I", 25518);
                Error(q, "SELECT COUNT(*) FROM Totals GROUP BY SUM(I)", 25519);
                Error(q, "SELECT COUNT(*) FROM Totals GROUP BY 1+1", 25552);
                Error(q, "SELECT COUNT(*) FROM Totals GROUP BY G ORDER BY LEN(MAX(G))", 25520);
                q.Parameters.AddWithValue("@offset", 1);
                Error(q, "SELECT I+@offset FROM Totals GROUP BY I+@offset", 25515);
                Error(q, "SELECT COUNT(*) FROM Totals GROUP BY @offset", 25552);
                q.Parameters.Clear();
                Error(q, "SELECT SUM(MAX(I)) FROM Totals", 25516);
                Error(q, "SELECT SUM(I) FROM Totals WHERE SUM(I)>0", 25525);
                Error(q, "SELECT LEN(G), SUM(I) FROM Totals", 25515);
                Error(q, "SELECT G,SUM(I) FROM Totals", 25515);
                Error(q, "SELECT SUM(L) FROM Totals", 25922);
                Error(q, "SELECT AVG(G) FROM Totals", 25922);
                Error(q, "SELECT G FROM Totals GROUP BY G ORDER BY COUNT(*)", 25520);
                q.CommandText = "UPDATE Totals SET I=2147483647";
                q.ExecuteNonQuery();
                Error(q, "SELECT SUM(I) FROM Totals", 25901);
                Error(q, "SELECT AVG(I) FROM Totals", 25901);
                tx.Rollback();
            }
        }
    }
}
