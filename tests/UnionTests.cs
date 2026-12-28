using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// Shared between the .NET Framework CE 4 and managed test clients.
public static class UnionTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Rows(SqlCeCommand q, string sql, params object[] expected)
    {
        q.CommandText = sql;
        using (var r = q.ExecuteReader())
        {
            int i = 0;
            while (r.Read())
                for (int j = 0; j < r.FieldCount; j++, i++)
                    Check(i < expected.Length && Equals(expected[i], r[j]), sql + " at " + i + " got " + r[j]);
            Check(i == expected.Length, "Row count for " + sql);
        }
    }

    static void Reject(SqlCeCommand q, string sql, int code)
    {
        q.CommandText = sql;
        try { q.ExecuteScalar(); throw new Exception("Accepted " + sql); }
        catch (SqlCeException e) { Check(e.NativeError == code, sql + " error " + e.NativeError); }
    }

    // Keep the failure stage in the reference. A field failure lets the reader
    // continue, while a sort can fail before the first row is available.
    static void TraceChain(SqlCeCommand q, TextWriter lines, ResultSetOptions? options)
    {
        lines.Write("{0} {1} ", q.CommandText, options.HasValue ? options.ToString() : "reader");
        string stage = "open";
        try
        {
            using (var r = options.HasValue ? q.ExecuteResultSet(options.Value) : q.ExecuteReader())
            {
                stage = "read";
                while (r.Read())
                {
                    lines.Write("{0}=", r.GetInt32(0));
                    try { lines.Write("{0} ", r.GetInt32(1)); }
                    catch (SqlCeException e) { lines.Write("field({0},{1}) ", e.NativeError, e.HResult); }
                }
                lines.WriteLine("end");
            }
        }
        catch (SqlCeException e) { lines.WriteLine("{0}({1},{2})", stage, e.NativeError, e.HResult); }
    }

    static void TraceChains(SqlCeCommand q, TextWriter lines)
    {
        string[] patterns = { "{0}{1}{2}{3}{4}{5}{6}", "({0}{1}{2}){3}({4}{5}{6})",
            "{0}{1}({2}{3}{4}{5}{6})", "({0}{1}{2}{3}{4}){5}{6}", "{0}{1}({2}{3}({4}{5}{6}))" };
        var ops = new[] { " UNION ", " UNION ALL " };
        for (int bad = 0; bad < 4; bad++)
        {
            var terms = new[] { "SELECT 1 AS id,1 AS v", "SELECT 2 AS id,2 AS v",
                "SELECT 4 AS id,4 AS v", "SELECT 1 AS id,1 AS v" };
            terms[bad] = "SELECT 3 AS id,'bad' AS v";
            foreach (string a in ops)
            foreach (string b in ops)
            foreach (string c in ops)
            foreach (string pattern in patterns)
            {
                q.CommandText = string.Format(pattern, terms[0], a, terms[1], b, terms[2], c, terms[3]);
                TraceChain(q, lines, null);
                TraceChain(q, lines, ResultSetOptions.None);
                TraceChain(q, lines, ResultSetOptions.Scrollable);
                TraceChain(q, lines, ResultSetOptions.Updatable);
            }
        }
    }

    static void TraceDerived(SqlCeCommand q, TextWriter lines)
    {
        q.CommandText = "CREATE TABLE K (k int PRIMARY KEY)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO K VALUES (1)";
        q.ExecuteNonQuery();
        foreach (string text in new[] { "2", "bad" })
        {
            string source = "(SELECT 1 AS id,1 AS v UNION ALL SELECT 2 AS id,'" + text +
                "' AS v UNION ALL SELECT 3 AS id,'3' AS v) d";
            foreach (string sql in new[]
            {
                "SELECT d.id,d.v FROM #", "SELECT d.id,0 FROM #", "SELECT d.id,d.v+1 FROM #",
                "SELECT TOP(1) d.id,d.v FROM #", "SELECT d.id,d.v FROM # WHERE d.id=2",
                "SELECT d.id,d.v FROM # WHERE d.id=1 ORDER BY d.id", "SELECT d.id,d.v FROM # WHERE d.id>8",
                "SELECT d.id,0 FROM # ORDER BY d.id", "SELECT d.id,d.v FROM # ORDER BY d.id",
                "SELECT d.id,d.v FROM # ORDER BY d.v", "SELECT DISTINCT d.id,d.v FROM #",
                "SELECT DISTINCT d.id,0 FROM #", "SELECT d.id,d.v FROM # WHERE d.v IS NOT NULL",
                "SELECT d.id,d.v FROM # WHERE d.id=1 AND d.v>0", "SELECT d.id,d.v FROM # WHERE d.v>0 AND d.id=1",
                "SELECT d.id,d.v FROM # WHERE d.id<>2 AND d.v>0", "SELECT d.id,d.v FROM # WHERE d.v>0 AND d.id<>2",
                "SELECT d.id,d.v FROM # WHERE d.id<2 AND d.v>0", "SELECT d.id,d.v FROM # WHERE d.v>0 AND d.id<2",
                "SELECT d.id,d.v FROM # WHERE d.id=2 OR d.v>0", "SELECT d.id,d.v FROM # WHERE d.v>0 OR d.id=2",
                "SELECT d.id,d.v FROM # INNER JOIN K ON d.id=K.k", "SELECT d.id,d.v FROM # LEFT JOIN K ON d.id=K.k",
                "SELECT K.k,d.v FROM K LEFT JOIN # ON d.id=K.k", "SELECT d.id,d.v FROM # JOIN K ON d.v=K.k",
                "SELECT z.id,z.v FROM (SELECT d.id,d.v FROM #) z", "SELECT COUNT(*),0 FROM #",
                "SELECT COUNT(*),SUM(d.v) FROM #", "SELECT MIN(d.v),MAX(d.v) FROM #",
                "SELECT d.v,COUNT(*) FROM # GROUP BY d.v ORDER BY d.v"
            })
            {
                q.CommandText = sql.Replace("#", source);
                TraceChain(q, lines, null);
                TraceChain(q, lines, ResultSetOptions.None);
                TraceChain(q, lines, ResultSetOptions.Scrollable);
            }
        }
    }

    public static void CompareTypes(string reference, bool export)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        string[] types = ("bit tinyint smallint int bigint money numeric(8,3) numeric(26,9) float real " +
            "datetime uniqueidentifier binary(4) varbinary(8) nchar(4) nvarchar(8) ntext image rowversion").Split(' ');
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            using (var lines = new StringWriter(System.Globalization.CultureInfo.InvariantCulture))
            {
                db.Open();
                var fields = new string[types.Length];
                for (int i = 0; i < fields.Length; i++) fields[i] = "c" + i + " " + types[i];
                q.CommandText = "CREATE TABLE Pairs (" + string.Join(",", fields) + ")";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Pairs(c0) VALUES(NULL)";
                q.ExecuteNonQuery();
                q.CommandText = "SELECT 1 AS id, c6 AS amount FROM Pairs UNION ALL SELECT 2, c18 FROM Pairs";
                using (var r = q.ExecuteReader())
                {
                    Check(r.Read() && r.IsDBNull(1) && r.Read() && r.GetInt32(0) == 2, "Read before rowversion conversion.");
                    ConversionFailure(() => r.GetSqlDecimal(1), 26306, true);
                    Check(!r.Read(), "Read after rowversion conversion.");
                }
                foreach (string op in new[] { " UNION ", " UNION ALL " })
                for (int i = 0; i < types.Length; i++)
                for (int j = 0; j < types.Length; j++)
                {
                    q.CommandText = "SELECT c" + i + " FROM Pairs" + op + "SELECT c" + j + " FROM Pairs";
                    lines.Write(types[i] + op + types[j] + ": ");
                    try
                    {
                        using (var r = q.ExecuteReader())
                        {
                            var schema = r.GetSchemaTable();
                            if (schema == null) throw new Exception(q.CommandText);
                            var s = schema.Rows[0];
                            int count = 0;
                            while (r.Read())
                            {
                                // CE can defer a UNION ALL conversion until field access.
                                r.GetValue(0);
                                count++;
                            }
                            lines.WriteLine("{0} {1} {2} {3} {4}", r.GetDataTypeName(0), s["ColumnSize"],
                                s["NumericPrecision"], s["NumericScale"], count);
                        }
                    }
                    catch (SqlCeException ex) { lines.WriteLine("{0} {1}", ex.NativeError, ex.HResult); }
                }
                TraceChains(q, lines);
                TraceDerived(q, lines);
                if (export) File.WriteAllText(reference, lines.ToString());
                else
                {
                    var expected = File.ReadAllLines(reference);
                    using (var actual = new StringReader(lines.ToString()))
                    {
                        foreach (var line in expected)
                        {
                            string got = actual.ReadLine() ?? "";
                            Check(line == got, "Expected " + line + " got " + got);
                        }
                        Check(actual.ReadLine() == null, "Incomplete UNION reference");
                    }
                }
            }
        }
        finally { File.Delete(path); }
    }

    static void ConversionFailure(Action read, int code, bool field)
    {
        try { read(); throw new Exception("Missing UNION conversion failure."); }
        catch (SqlCeException e)
        {
            Check(e.NativeError == code && e.HResult == (field ? -2147467259 : -2147217900) &&
                e.Errors[0].NumericErrorParameters[0] == (field ? 0 : 2), e.ToString());
        }
    }

    static void CheckConversionTiming(SqlCeCommand q)
    {
        const string first = "SELECT 1 AS id,1 AS v";
        const string bad = "SELECT 2,'bad'";
        string mixed = first + " UNION " + first + " UNION ALL " + bad;
        q.CommandText = mixed;
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 1 && r.Read() && r.GetInt32(0) == 2, "Mixed branch rows");
            ConversionFailure(() => r.GetInt32(1), 26306, true);
            Check(!r.Read(), "Mixed branch duplicate");
        }
        q.CommandText = first + " UNION ALL " + bad;
        Check(Equals(q.ExecuteScalar(), 1), "Scalar accessed an unused UNION field.");
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.Read() && r.GetInt32(0) == 2, "Read past a bad conversion.");
            ConversionFailure(() => r.IsDBNull(1), 26306, true);
            ConversionFailure(() => r.GetInt32(1), 26306, true);
            ConversionFailure(() => r.GetValue(1), 26306, true);
            ConversionFailure(() => r.GetValues(new object[2]), 26306, true);
            Check(r.GetValues(new object[1]) == 1 && Equals(r["id"], 2) && !r.Read(), "Read after conversion error.");
        }
        q.CommandText = bad + " UNION ALL " + first;
        using (var r = q.ExecuteReader())
            Check(r.Read() && r.Read() && r.GetInt32(1) == 1, "Skip invalid first row.");
        q.CommandText = "SELECT CAST(1 AS tinyint) AS v UNION ALL SELECT '500'";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.Read(), "Read before overflow.");
            ConversionFailure(() => r.GetByte(0), 25901, true);
        }
        foreach (var sql in new[] { first + " UNION " + bad, first + " UNION ALL " + bad + " ORDER BY id",
            mixed + " ORDER BY id", first + " UNION ALL (" + first + " UNION " + bad + ")" })
        {
            q.CommandText = sql;
            using (var r = q.ExecuteReader())
            {
                ConversionFailure(() => r.Read(), 26306, false);
                ConversionFailure(() => r.Read(), 26306, false);
            }
        }
    }

    static void CursorFailure(SqlCeCommand q, string sql, ResultSetOptions options, int code,
        int first = -1, int other = 0)
    {
        q.CommandText = sql;
        try { q.ExecuteResultSet(options).Dispose(); throw new Exception("Accepted cursor for " + sql); }
        catch (SqlCeException e)
        {
            var args = e.Errors[0].NumericErrorParameters;
            Check(e.NativeError == code && e.HResult == -2147217900 &&
                args[0] == (first < 0 ? (int)options : first) && args[1] == other, sql + " " + e);
        }
    }

    static void CheckDerivedConversions(SqlCeCommand q)
    {
        const string source = "(SELECT 1 AS id,1 AS v UNION ALL SELECT 2 AS id,'bad' AS v " +
            "UNION ALL SELECT 3 AS id,'3' AS v) d";
        Rows(q, "SELECT d.id FROM " + source + " ORDER BY d.id", 1, 2, 3);
        Rows(q, "SELECT d.v FROM " + source + " WHERE d.id IN (1,3) ORDER BY d.id", 1, 3);
        Rows(q, "SELECT d.v FROM " + source + " JOIN Entries e ON d.id=e.Id WHERE e.Id=1", 1);
        Rows(q, "SELECT COUNT(*) FROM " + source, 3);
        q.CommandText = "CREATE TABLE Projected (Id int)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO Projected(Id) SELECT d.id FROM " + source;
        Check(q.ExecuteNonQuery() == 3, "Unused conversion in insert source");
        q.CommandText = "INSERT INTO Projected(Id) SELECT d.v FROM " + source + " WHERE d.id=1";
        Check(q.ExecuteNonQuery() == 1, "Filtered insert source");
        foreach (var filter in new[] { "", " WHERE d.v>0" })
        {
            q.CommandText = "INSERT INTO Projected(Id) SELECT d.v FROM " + source + filter;
            ConversionFailure(() => q.ExecuteNonQuery(), 26306, false);
            Rows(q, "SELECT COUNT(*) FROM Projected", 4);
        }
        q.CommandText = "SELECT d.id,d.v FROM " + source + " WHERE d.v>0";
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 1, "First derived row");
            ConversionFailure(() => r.Read(), 26306, false);
            Check(r.Read() && r.GetInt32(1) == 3 && !r.Read(), "Resume derived filter");
        }
        q.CommandText = "SELECT d.id,d.v FROM " + source + " JOIN Entries e ON d.v>=e.Id WHERE e.Id=1";
        using (var r = q.ExecuteReader())
        {
            ConversionFailure(() => r.Read(), 26306, false);
            Check(r.Read() && r.GetInt32(0) == 1 && r.Read() && r.GetInt32(1) == 3 && !r.Read(), "Resume derived join");
        }
        q.CommandText = "SELECT COUNT(*),SUM(d.v) FROM " + source;
        using (var r = q.ExecuteReader())
        {
            ConversionFailure(() => r.Read(), 26306, false);
            Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == 4 && !r.Read(), "Resume scalar aggregate");
        }
    }

    static void CheckUnionCursors(SqlCeCommand q, bool managed)
    {
        const string first = "SELECT 1 AS id,1 AS v";
        const string bad = "SELECT 2,'bad'";
        const string chain = first + " UNION ALL " + bad + " UNION ALL SELECT 3,3";
        const ResultSetOptions keyset = ResultSetOptions.Scrollable | ResultSetOptions.Updatable;
        CursorFailure(q, chain, ResultSetOptions.Updatable, 25603);
        CursorFailure(q, chain, keyset, 25599);
        CursorFailure(q, first + " UNION " + bad, ResultSetOptions.Sensitive, 25586);
        CursorFailure(q, first + " UNION " + bad, keyset, 25595);
        CursorFailure(q, first + " UNION ALL " + bad + " ORDER BY id", ResultSetOptions.Updatable, 25602);
        CursorFailure(q, "SELECT Id,Qty FROM Entries UNION ALL " + first, keyset, 25557, 3, 2);
        CursorFailure(q, first + " UNION ALL SELECT Id,Qty FROM Entries", keyset, 25557, 2, 3);

        q.CommandText = chain;
        using (var rs = q.ExecuteResultSet(ResultSetOptions.None))
        {
            Check(rs.Read() && rs.Read() && rs.GetInt32(0) == 2, "Forward cursor conversion");
            ConversionFailure(() => rs.GetValue(1), 26306, true);
            Check(rs.Read() && rs.GetInt32(1) == 3 && !rs.Read(), "Forward cursor recovery");
        }
        foreach (var options in new[] { ResultSetOptions.Insensitive, ResultSetOptions.Scrollable,
            ResultSetOptions.Scrollable | ResultSetOptions.Insensitive })
        {
            q.CommandText = bad + " UNION ALL " + first;
            ConversionFailure(() => q.ExecuteResultSet(options).Dispose(), 26306, false);
            q.CommandText = chain;
            using (var rs = q.ExecuteResultSet(options))
            {
                Check(rs.Read() && rs.GetInt32(0) == 1, "First insensitive row");
                ConversionFailure(() => rs.Read(), 26306, false);
                try { rs.GetValue(0); throw new Exception("Current value after failed fetch."); }
                catch (InvalidOperationException) { }
                Check(rs.Read() && rs.GetInt32(0) == 3 && !rs.Read(), "Continue after failed fetch");
                if (rs.Scrollable)
                    Check(rs.ReadLast() && rs.GetInt32(1) == 3 && rs.ReadPrevious() &&
                        rs.GetInt32(1) == 1, "Revisit fetched rows");
            }
        }
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Scrollable))
        {
            ConversionFailure(() => rs.ReadLast(), 26306, false);
            Check(rs.Read() && rs.GetInt32(0) == 1 && rs.ReadLast() && rs.GetInt32(0) == 3, "Retry last");
        }
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Scrollable))
        {
            ConversionFailure(() => rs.ReadRelative(2), 26306, false);
            Check(rs.Read() && rs.GetInt32(0) == 3, "Relative fetch bookmark");
        }
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Scrollable))
            Check(rs.ReadAbsolute(2) && rs.GetInt32(0) == 3, "Absolute fetch across failed conversion");
        foreach (var options in new[] { ResultSetOptions.None, ResultSetOptions.Scrollable, ResultSetOptions.Insensitive })
        {
            q.CommandText = first + " UNION ALL SELECT 2,'123'";
            using (var rs = q.ExecuteResultSet(options))
            {
                q.CommandText = "SELECT 7 AS id,8 AS v UNION ALL SELECT 9,10";
                Check(ReferenceEquals(rs, q.ExecuteResultSet(options, rs)), "Reuse UNION cursor");
                Check(rs.Read() && rs.GetInt32(0) == 7 && rs.GetInt32(1) == 8 && rs.Read(), "Rebound rows");
                // CE 4 can repeat cached fields after reuse. Require fresh data on the managed cursor.
                if (managed) Check(rs.GetInt32(0) == 9 && rs.GetInt32(1) == 10, "Stale rebound row");
                Check(!rs.Read(), "Rebound cursor length");
            }
        }
    }

    static void CheckTypes(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE MixedTypes (A binary(4), B varbinary(8), G uniqueidentifier, T ntext, I image)";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO MixedTypes (A,B) VALUES (0x11,0x2233)";
        q.ExecuteNonQuery();
        foreach (bool all in new[] { true, false })
        {
            q.CommandText = "SELECT A FROM MixedTypes UNION " + (all ? "ALL " : "") + "SELECT B FROM MixedTypes";
            using (var r = q.ExecuteReader())
            {
                Check(r.GetDataTypeName(0) == "Binary", "Mixed binary type");
                Check(r.Read() && ((byte[])r[0]).Length == (all ? 4 : 8), "Fixed field width");
                Check(r.Read() && BitConverter.ToString((byte[])r[0]) == "22-33-00-00-00-00-00-00", "Binary padding");
            }
        }
        Reject(q, "SELECT T FROM MixedTypes UNION SELECT T FROM MixedTypes", 25957);
        Reject(q, "SELECT B FROM MixedTypes UNION SELECT I FROM MixedTypes", 25548);
        Reject(q, "SELECT T FROM MixedTypes UNION ALL SELECT NULL", 25947);
        q.CommandText = "SELECT 1, G FROM MixedTypes UNION ALL SELECT 1, 2";
        try { q.ExecuteReader().Dispose(); throw new Exception("Accepted GUID and integer."); }
        catch (SqlCeException e)
        {
            var error = e.Errors[0];
            Check(e.NativeError == 25949 && error.NumericErrorParameters[0] == 1 &&
                error.ErrorParameters[0] == "uniqueidentifier" && error.ErrorParameters[1] == "int", "UNION type error");
        }
    }

    public static void Run(string path, bool extensions = false)
    {
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                CheckConversionTiming(q);
                CheckTypes(q);
                q.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Qty int)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Entries VALUES(1, NULL)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO Entries VALUES(2, 1)";
                q.ExecuteNonQuery();
                CheckUnionCursors(q, extensions);
                CheckDerivedConversions(q);
                Rows(q, "SELECT a.Id,b.Id FROM Entries a RIGHT OUTER JOIN Entries b ON a.Qty=b.Id ORDER BY b.Id",
                    2, 1, DBNull.Value, 2);
                Rows(q, "SELECT a.Id,b.Id,c.Id FROM Entries a JOIN Entries b " +
                    "LEFT JOIN Entries c ON b.Qty=c.Id ON a.Id=b.Id ORDER BY a.Id", 1, 1, DBNull.Value, 2, 2, 1);
                q.CommandText = "SELECT Id,Id,1 FROM Entries UNION ALL SELECT Id,Qty,2 FROM Entries";
                using (var r = q.ExecuteReader())
                {
                    Check(r.GetName(0) == "Id" && r.GetName(1) == "Id" && r.GetName(2) == "Column1",
                        "Repeated field names in UNION");
                    Check(r.GetOrdinal("Id") == 0, "First matching field");
                }
                Reject(q, "SELECT Id AS n,Qty AS n FROM Entries", 25523);
                Rows(q, "SELECT a.Id,x.Id FROM Entries a CROSS APPLY " +
                    "(SELECT b.Id FROM (SELECT 1 AS n) d LEFT JOIN Entries b ON b.Id=a.Qty) x ORDER BY a.Id",
                    1, DBNull.Value, 2, 1);
                Rows(q, "SELECT a.Id,x.Id FROM Entries a OUTER APPLY " +
                    "(SELECT d.Id FROM (SELECT TOP(1) b.Id FROM Entries b WHERE b.Id=a.Qty ORDER BY b.Id) d " +
                    "JOIN Entries c ON d.Id=c.Id) x ORDER BY a.Id", 1, DBNull.Value, 2, 1);
                Rows(q, "SELECT 5 & 3, 5 | 2, 5 ^ 3, ~5, ~CAST(1 AS tinyint), 2 & 1+1, 1 | 2 & 4, NULL & 1",
                    1, 7, 6, -6, (byte)254, 1, 0, DBNull.Value);
                Reject(q, "SELECT 1.2 & 1", 25917);
                Reject(q, "SELECT ~1.0", 25918);
                q.Parameters.AddWithValue("@mask", 5);
                Rows(q, "SELECT @mask & 3, ~@mask", 1L, -6L);
                q.Parameters.Clear();
                if (!extensions) Reject(q, "UPDATE Entries SET Qty=(SELECT MAX(Qty) FROM Entries)", 25501);
                else
                {
                    using (var tx = db.BeginTransaction())
                    {
                        q.Transaction = tx;
                        q.CommandText = "UPDATE Entries SET Qty=(SELECT MAX(Qty) FROM Entries)";
                        Check(q.ExecuteNonQuery() == 2, "Scalar aggregate assignment");
                        Rows(q, "SELECT Qty FROM Entries ORDER BY Id", 1, 1);
                        q.CommandText = "UPDATE Entries SET Qty=(SELECT s.Id FROM Entries s WHERE s.Id=Entries.Id)";
                        Check(q.ExecuteNonQuery() == 2, "Correlated assignment");
                        q.CommandText = "UPDATE Entries SET Qty=(SELECT s.Qty FROM Entries s WHERE s.Id=3-Entries.Id)";
                        Check(q.ExecuteNonQuery() == 2, "Self-referencing assignment");
                        Rows(q, "SELECT Qty FROM Entries ORDER BY Id", 2, 1);
                        q.CommandText = "UPDATE Entries SET Qty=(SELECT s.Id FROM Entries s WHERE s.Id>=Entries.Id)";
                        try { q.ExecuteNonQuery(); throw new Exception("Expected scalar cardinality error"); }
                        catch (InvalidOperationException) { }
                        Rows(q, "SELECT Qty FROM Entries ORDER BY Id", 2, 1);
                        q.CommandText = "UPDATE Entries SET Qty=(SELECT s.Id FROM Entries s WHERE s.Id=?) WHERE Id=?";
                        q.Parameters.AddWithValue("@source", 5);
                        q.Parameters.AddWithValue("@target", 2);
                        Check(q.ExecuteNonQuery() == 1, "Parameterized scalar assignment");
                        q.Parameters.Clear();
                        Rows(q, "SELECT Qty FROM Entries ORDER BY Id", 2, DBNull.Value);
                        tx.Rollback();
                        q.Transaction = null;
                    }
                    Rows(q, "SELECT Qty FROM Entries ORDER BY Id", DBNull.Value, 1);
                }
                if (extensions) Rows(q, "SELECT (SELECT 1) FROM Entries", 1, 1);
                else Reject(q, "SELECT (SELECT 1) FROM Entries", 25501);
                Reject(q, "SELECT Id FROM Entries WHERE (Id=1)=(1=0)", 25501);
                Rows(q, "SELECT Id FROM Entries WHERE (CASE WHEN Id=1 THEN 3 ELSE 4 END)=3", 1);
                Reject(q, "SELECT Id FROM Entries WHERE Id IS DISTINCT FROM Qty", 25501);
                Reject(q, "SELECT Id FROM Entries WHERE (Id=Qty) IS FALSE", 25501);
                Reject(q, "SELECT Id FROM Entries WHERE Id <=> Qty", 25501);
                Rows(q, "SELECT a.Id FROM Entries a WHERE EXISTS (SELECT MAX(b.Id) FROM Entries b " +
                    "GROUP BY b.Id HAVING MAX(b.Id)=a.Id) ORDER BY a.Id", 1, 2);
                Rows(q, "SELECT a.Id FROM Entries a WHERE EXISTS (SELECT 1 FROM Entries b " +
                    "CROSS APPLY (SELECT TOP(1) c.Id FROM Entries c WHERE c.Id=a.Id ORDER BY c.Id) d " +
                    "WHERE b.Id=d.Id AND b.Id=2)", 2);
#if NET8_0_OR_GREATER
                // The native x86 engine crashed while reading this nullable variant.
                Rows(q, "SELECT a.Id FROM Entries a WHERE EXISTS (SELECT MAX(b.Id) FROM Entries b " +
                    "GROUP BY b.Qty HAVING MAX(b.Id)=a.Id) ORDER BY a.Id", 1, 2);
                Rows(q, "SELECT a.Id FROM Entries a WHERE EXISTS (SELECT 1 FROM Entries b " +
                    "CROSS APPLY (SELECT TOP(1) c.Id FROM Entries c WHERE c.Id=a.Qty ORDER BY c.Id) d " +
                    "WHERE b.Id=d.Id)", 2);
#endif
                Rows(q, "SELECT a.Id FROM Entries a WHERE 1 IN (SELECT d.V FROM " +
                    "(SELECT a.Qty AS V UNION ALL SELECT 5 AS V) d)", 2);
                Rows(q, "SELECT Id FROM Entries WHERE NULL IN (0,1)");
                Rows(q, "SELECT Id FROM Entries WHERE 2 NOT IN (Qty,Id)");
                Rows(q, "SELECT Id FROM Entries WHERE 1 IN (Qty,Id) ORDER BY Id", 1, 2);
                q.Parameters.Add("@n", SqlDbType.Int).Value = 2;
                Rows(q, "SELECT Id FROM Entries WHERE @n IN (Qty,Id)", 2);
                q.Parameters.Clear();
                Reject(q, "SELECT DECODE(Id,Id,0,1) FROM Entries", 25921);
                Rows(q, "SELECT 3 UNION ALL (SELECT 1 UNION SELECT 3)", 3, 1, 3);
                Rows(q, "((SELECT 2 AS x) UNION SELECT 3) ORDER BY x DESC", 3, 2);
                Rows(q, "SELECT 2 UNION ((SELECT 4) UNION ALL (SELECT 2))", 2, 4);
                Rows(q, "SELECT Id FROM Entries WHERE Id IN ((SELECT 1) UNION SELECT 4)", 1);
                Rows(q, "SELECT Id FROM Entries WHERE EXISTS ((SELECT Id FROM Entries)) ORDER BY Id", 1, 2);
                Rows(q, "SELECT ALL d.n FROM (SELECT 1 AS n UNION ALL SELECT 1 AS y) AS d", 1, 1);
                Rows(q, "SELECT x.Id FROM (SELECT TOP(1) Id FROM Entries ORDER BY Id DESC) x", 2);
                Rows(q, "SELECT Id FROM (SELECT Id FROM Entries ORDER BY Id OFFSET 1 ROWS) a", 2);
                Rows(q, "SELECT d.k FROM Entries e JOIN (SELECT Id AS k FROM Entries) d ON e.Qty=d.k", 1);
                Rows(q, "SELECT COUNT(*) FROM (SELECT Id FROM Entries WHERE Id<0) x", 0);
                Rows(q, "SELECT SUM(t.total) FROM (SELECT Qty, COUNT(*) AS total FROM Entries GROUP BY Qty) t", 2);
                Rows(q, "SELECT z.n FROM (SELECT x.n FROM (SELECT 4 AS n) x) z", 4);
                q.CommandText = "SELECT d.k FROM (SELECT Id AS k FROM Entries) d";
                using (var reader = q.ExecuteReader(CommandBehavior.SchemaOnly))
                {
                    var schema = reader.GetSchemaTable();
                    Check(schema != null && Equals(schema.Rows[0]["BaseTableName"], "Entries") &&
                        Equals(schema.Rows[0]["BaseColumnName"], "Id") &&
                        Equals(schema.Rows[0]["IsExpression"], false), "Derived column origin.");
                }
                Reject(q, "SELECT 1 UNION (SELECT Id FROM Entries ORDER BY Id)", 25501);
                Reject(q, "SELECT * FROM (SELECT Id FROM Entries)", 25501);
                Reject(q, "SELECT * FROM (SELECT Id FROM Entries) x(k)", 25501);
                Reject(q, "SELECT * FROM (SELECT 2) x", 25632);
                Reject(q, "SELECT * FROM (SELECT 2 AS k UNION SELECT 3) x", 25632);
                Reject(q, "SELECT * FROM (SELECT Id,Id FROM Entries) x", 25633);
                Reject(q, "SELECT * FROM (SELECT 1 AS k,2 AS k) x", 25523);
                Reject(q, "SELECT * FROM (SELECT Id FROM Entries ORDER BY Id) x", 25628);
                q.CommandText = "SELECT d.v, d.k FROM (SELECT Id AS k, Qty AS v FROM Entries WHERE Id>0) d ORDER BY d.k DESC";
                using (var rs = q.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable))
                {
                    Check(rs.ReadFirst() && rs.GetInt32(1) == 2, "Sorted derived cursor.");
                    rs.SetInt32(0, 7);
                    rs.Update();
                }
                Rows(q, "SELECT Id, Qty FROM Entries ORDER BY Id", 1, DBNull.Value, 2, 7);
                using (var tx = db.BeginTransaction())
                {
                    using (var cmd = new SqlCeCommand("SELECT d.v FROM (SELECT Id AS k, Qty AS v FROM Entries) d WHERE d.k=@id", db, tx))
                    {
                        cmd.Parameters.AddWithValue("@id", 2);
                        using (var rs = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
                        {
                            Check(rs.Read() && rs.GetInt32(0) == 7, "Filtered derived cursor.");
                            rs.Delete();
                        }
                        cmd.Parameters.Clear();
                        Rows(cmd, "SELECT COUNT(*) FROM Entries", 1);
                    }
                    tx.Rollback();
                }
                Rows(q, "SELECT Id, Qty FROM Entries ORDER BY Id", 1, DBNull.Value, 2, 7);
                q.CommandText = "SELECT d.n FROM (SELECT Id+1 AS n FROM Entries) d";
                try { q.ExecuteResultSet(ResultSetOptions.Updatable).Dispose(); throw new Exception("Computed cursor."); }
                catch (SqlCeException e) { Check(e.NativeError == 25612, "Derived expression error."); }
                q.CommandText = "SELECT d.Id FROM (SELECT Id FROM Entries UNION ALL SELECT Qty FROM Entries) d";
                try { q.ExecuteResultSet(ResultSetOptions.Updatable).Dispose(); throw new Exception("Derived union."); }
                catch (SqlCeException e) { Check(e.NativeError == 25609, "Derived union error."); }
                q.CommandText = "UPDATE Entries SET Qty=1 WHERE Id=2";
                q.ExecuteNonQuery();
                Rows(q, "SELECT 3 UNION SELECT 1 UNION ALL SELECT 1", 1, 3, 1);
                Rows(q, "SELECT 3 UNION ALL SELECT 1 UNION SELECT 3", 1, 3);
                Rows(q, "SELECT 'UNION' UNION ALL SELECT 'ok'", "UNION", "ok");
                Rows(q, "SELECT 'A' UNION SELECT 'a'", "A");
                Rows(q, "SELECT NULL UNION SELECT 1 UNION SELECT NULL", DBNull.Value, 1);
                Rows(q, "SELECT 1 UNION SELECT '01'", 1);
                Rows(q, "SELECT 1 UNION ALL SELECT CAST(2 AS bigint)", 1L, 2L);
                Rows(q, "SELECT 1.234 UNION ALL SELECT 23.45", 1.234m, 23.45m);
                Rows(q, "SELECT Id AS z FROM Entries UNION SELECT Qty FROM Entries ORDER BY z DESC", 2, 1, DBNull.Value);
                Rows(q, "SELECT Id AS z FROM Entries UNION ALL SELECT Qty FROM Entries ORDER BY z OFFSET 1 ROWS FETCH NEXT 2 ROWS ONLY", 1, 1);
                Rows(q, "SELECT Id FROM Entries WHERE Id<0 UNION ALL SELECT MAX(Qty) FROM Entries WHERE Id<0", DBNull.Value);
                Rows(q, "SELECT Id, Qty FROM Entries UNION SELECT 2, 1 UNION ALL SELECT 2, 4 ORDER BY Id DESC, Qty", 2, 1, 2, 4, 1, DBNull.Value);
                Rows(q, "SELECT Id FROM Entries WHERE Id IN (SELECT 2 UNION SELECT 3)", 2);
                Rows(q, "SELECT a.Id FROM Entries a WHERE EXISTS (SELECT b.Id FROM Entries b WHERE b.Qty=a.Id UNION ALL SELECT 3 WHERE 1=0)", 1);
                q.CommandText = "SELECT Id AS k FROM Entries UNION ALL SELECT 3 ORDER BY k DESC";
                using (var reader = q.ExecuteReader(CommandBehavior.SingleRow))
                    Check(reader.Read() && reader.GetInt32(0) == 3 && !reader.Read(), "SingleRow.");
                using (var reader = q.ExecuteReader(CommandBehavior.SchemaOnly))
                    Check(reader.GetName(0) == "k" && reader.GetFieldType(0) == typeof(int) && !reader.Read(), "SchemaOnly.");
                q.CommandText = "SELECT Id FROM Entries UNION ALL SELECT Id FROM Entries";
                try { q.ExecuteResultSet(ResultSetOptions.Updatable).Dispose(); throw new Exception("Writable union."); }
                catch (SqlCeException e) { Check(e.NativeError == 25609, "Cursor error."); }
                Reject(q, "SELECT 1 UNION SELECT 1, 2", 25557);
                Reject(q, "SELECT 1 UNION SELECT 'A'", 26306);
                Reject(q, "SELECT 1 UNION SELECT 2 ORDER BY 1", 25547);
                Reject(q, "SELECT 1 UNION SELECT 2 ORDER BY Column1", 25503);
                Rows(q, "SELECT 1 AS Column1 UNION SELECT 2 ORDER BY Column1 DESC", 2, 1);
                Reject(q, "SELECT Id FROM Entries UNION SELECT Qty FROM Entries ORDER BY Qty", 25503);
                Reject(q, "SELECT 1 AS x UNION SELECT 2 ORDER BY x+1", 25638);
                q.CommandText = "INSERT INTO Entries(Id) SELECT 3 UNION ALL SELECT 4";
                Check(q.ExecuteNonQuery() == 2, "Inserted count.");
                q.CommandText = "INSERT INTO Entries(Id) SELECT 5 UNION ALL SELECT 'bad'";
                try { q.ExecuteNonQuery(); throw new Exception("Invalid conversion."); }
                catch (SqlCeException) { }
                Rows(q, "SELECT COUNT(*) FROM Entries", 4);
            }
        }
        finally { File.Delete(path); }
    }
}
