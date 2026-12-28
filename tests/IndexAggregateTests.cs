using System;
using System.Data.SqlServerCe;
using System.IO;

// Shared by the .NET Framework CE 4 runner and the managed provider.
public static class IndexAggregateTests
{
    static void Check(SqlCeCommand q, string sql, params object[] expected)
    {
        q.CommandText = sql;
        using (var r = q.ExecuteReader())
        {
            if (!r.Read() || r.FieldCount != expected.Length) throw new Exception(sql);
            for (int i = 0; i < expected.Length; i++)
                if (!object.Equals(expected[i], r.GetValue(i)))
                    throw new Exception(sql + " column " + i + " returned " + r.GetValue(i));
            if (r.Read()) throw new Exception("Multiple rows for " + sql);
        }
    }

    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    const string Summary = "SELECT COUNT(*), COUNT(x.Id), MIN(x.Id), MAX(x.Id), MIN(V), MAX(V) FROM Entries x";

    static void CheckGroupRanges(SqlCeConnection db, SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE GroupGrid(A int NOT NULL,B int NOT NULL)");
        using (var tx = db.BeginTransaction())
        {
            q.Transaction = tx;
            for (int a = 0; a < 10; a++)
                for (int b = 0; b < 10; b++)
                    Execute(q, "INSERT INTO GroupGrid VALUES(" + a + "," + b + ")");
            tx.Commit();
        }
        q.Transaction = null;
        Execute(q, "CREATE INDEX IXGridA ON GroupGrid(A,B)");
        Execute(q, "CREATE INDEX IXGridB ON GroupGrid(B,A)");
        foreach (int b in new[] { 4, 5, 6 })
        foreach (bool reverse in new[] { false, true })
        foreach (bool top in new[] { false, true })
        foreach (int mode in new[] { 0, 1, 2 })
        {
            string filter = reverse ? "B>=" + b + " AND A>=5" : "A>=5 AND B>=" + b;
            q.CommandText = "SELECT " + (top ? "TOP (2) " : "") +
                "A,B,COUNT(*) FROM GroupGrid WHERE " + filter + " GROUP BY A,B";
            using (var r = mode == 0 ? q.ExecuteReader() :
                q.ExecuteResultSet(mode == 1 ? ResultSetOptions.None : ResultSetOptions.Scrollable))
            {
                int count = top ? 2 : 5 * (10 - b);
                for (int i = 0; i < count; i++)
                {
                    // The first grouping index wins ties.
                    int x = 5 + (b > 5 ? i % 5 : i / (10 - b));
                    int y = b + (b > 5 ? i / 5 : i % (10 - b));
                    if (!r.Read() || r.GetInt32(0) != x || r.GetInt32(1) != y || r.GetInt32(2) != 1)
                        throw new Exception(q.CommandText + " mode " + mode + " row " + i);
                }
                if (r.Read()) throw new Exception("Extra group for " + q.CommandText);
            }
        }
        Execute(q, "DROP TABLE GroupGrid");
    }

    static void CheckTypedBounds(SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE LiteralBounds (A tinyint, B int, C datetime, D bit)");
        Execute(q, "INSERT INTO LiteralBounds VALUES(1,10,'1900-01-01',1)");
        Check(q, "SELECT COUNT(*) FROM LiteralBounds WHERE A<'-1' AND B='1e1' AND C=' ' AND D='2'", 1);
        Check(q, "SELECT COUNT(*) FROM LiteralBounds WHERE A='-1' OR B>'2147483648'", 0);
        Check(q, "SELECT COUNT(*) FROM LiteralBounds WHERE C='19000101'", 1);
        foreach (var literal in new[] { "'10.25'", "N'xx'" })
        {
            q.CommandText = "SELECT COUNT(*) FROM LiteralBounds WHERE B=" + literal;
            try { q.ExecuteScalar(); throw new Exception("Invalid integer comparison accepted."); }
            catch (SqlCeException e)
            {
                if (e.NativeError != 25955 || e.HResult != -2147467259 ||
                    e.Errors[0].ErrorParameters[0] != "int" || e.Errors[0].ErrorParameters[1] != "nvarchar") throw;
            }
        }
        Execute(q, "DROP TABLE LiteralBounds");
        Execute(q, "CREATE TABLE TextBounds (N numeric(4,2), Id int NOT NULL)");
        int id = 0;
        foreach (var literal in new[] { "-0.01", "0.00", "0.01", "1.11" })
            Execute(q, "INSERT INTO TextBounds VALUES (" + literal + "," + (++id) + ")");
        q.CommandText = "SELECT N FROM TextBounds WHERE N<'100'";
        using (var r = q.ExecuteReader())
        {
            for (int i = 0; i < 4; i++)
            {
                if (i == 0 || i == 3)
                {
                    try { r.Read(); throw new Exception("Missing text conversion error."); }
                    catch (SqlCeException e) { if (e.NativeError != 25920 || e.HResult != -2147467259) throw; }
                }
                else if (!r.Read() || r.GetDecimal(0) != (i - 1) / 100m)
                    throw new Exception("Missing numeric row after truncation.");
            }
            if (r.Read()) throw new Exception("Unexpected numeric row.");
        }
        Check(q, "SELECT COUNT(*) FROM TextBounds WHERE N<100", 4);
        Execute(q, "INSERT INTO TextBounds VALUES (-11.12,5)");
        Check(q, "SELECT COUNT(*) FROM TextBounds WHERE N<'100.00'", 4);
        Check(q, "SELECT COUNT(*) FROM TextBounds WHERE N<'-100.00'", 4);
        foreach (bool indexed in new[] { false, true })
        {
            if (indexed) Execute(q, "CREATE UNIQUE INDEX UXId ON TextBounds(Id)");
            Check(q, "SELECT N FROM TextBounds WHERE N<'100' AND Id=2", 0m);
            Check(q, "SELECT N FROM TextBounds WHERE Id=2 AND N<'100'", 0m);
            Check(q, "SELECT N FROM TextBounds WHERE N<'100' AND Id BETWEEN 3 AND 3", 0.01m);
            q.CommandText = "SELECT N FROM TextBounds WHERE N='100' AND Id>3 AND Id<5";
            using (var r = q.ExecuteReader())
            {
                int failures = 0;
                while (true)
                {
                    try { if (!r.Read()) break; throw new Exception("Unexpected text equality match."); }
                    catch (SqlCeException e) { if (e.NativeError != 25920 || ++failures > 3) throw; }
                }
                if (failures != (indexed ? 1 : 3)) throw new Exception("Wrong conversion error count: " + failures);
            }
        }
        Execute(q, "CREATE TABLE BoundsTest (Id int NOT NULL, N numeric(12,2), M money, D datetime, W numeric(35,3))");
        Execute(q, "INSERT INTO BoundsTest VALUES (1,-1.23,-0.0002,'2024-01-01',123456789012345678901234567890.125)");
        Execute(q, "INSERT INTO BoundsTest VALUES (2,0,0,'2024-01-01 00:00:00.003',123456789012345678901234567890.126)");
        Execute(q, "INSERT INTO BoundsTest VALUES (3,1.23,0.0001,'2024-01-01 00:00:00.007',NULL)");
        Execute(q, "INSERT INTO BoundsTest VALUES (4,1.24,0.0002,NULL,NULL)");
        Execute(q, "INSERT INTO BoundsTest VALUES (5,NULL,NULL,NULL,NULL)");
        foreach (bool indexed in new[] { false, true })
        {
            if (indexed)
            {
                Execute(q, "CREATE INDEX IXBN ON BoundsTest(N DESC,Id)");
                Execute(q, "CREATE INDEX IXBM ON BoundsTest(M)");
                Execute(q, "CREATE INDEX IXBD ON BoundsTest(D DESC)");
                Execute(q, "CREATE INDEX IXBW ON BoundsTest(W)");
            }
            Check(q, "SELECT COUNT(*),MIN(N),MAX(N) FROM BoundsTest WHERE N BETWEEN -1.231 AND 1.234",
                3, -1.23m, 1.23m);
            Check(q, "SELECT COUNT(*) FROM BoundsTest WHERE N=1.235", 1);
            Check(q, "SELECT Id FROM BoundsTest WHERE N=1.235", 4);
            Check(q, "SELECT COUNT(*) FROM BoundsTest WHERE N IN (-1.229,1.235)", 2);
            Check(q, "SELECT COUNT(*),MIN(M),MAX(M) FROM BoundsTest WHERE M>=-0.00015 AND M<0.00015",
                3, -0.0002m, 0.0001m);
            Check(q, "SELECT Id FROM BoundsTest WHERE M=-0.00005", 2);
            Check(q, "SELECT Id FROM BoundsTest WHERE M='-0.00015'", 2);
            Check(q, "SELECT COUNT(*),MIN(D),MAX(D) FROM BoundsTest WHERE D>'2024-01-01 00:00:00.001'",
                2, new DateTime(2024, 1, 1).AddMilliseconds(3), new DateTime(2024, 1, 1).AddMilliseconds(7));
            Check(q, "SELECT COUNT(*) FROM BoundsTest WHERE W=123456789012345678901234567890.125", 1);
            q.Parameters.AddWithValue("@p", 0.00019m);
            Check(q, "SELECT COUNT(*),MIN(M) FROM BoundsTest WHERE M=@p", 1, 0.0001m);
            q.Parameters.Clear();
            q.Parameters.AddWithValue("@p", 1.235m);
            Check(q, "SELECT COUNT(*),MAX(N) FROM BoundsTest WHERE N=@p", 1, 1.24m);
            q.Parameters.Clear();
        }
        Execute(q, "DROP INDEX BoundsTest.IXBM");
        Execute(q, "CREATE UNIQUE INDEX UXMoney ON BoundsTest(M)");
        q.CommandText = "SELECT Id FROM BoundsTest WHERE M=@p";
        var amount = q.Parameters.AddWithValue("@p", 0.00019m);
        if (!object.Equals(q.ExecuteScalar(), 3)) throw new Exception("Initial money lookup.");
        amount.Value = 0.00029m;
        if (!object.Equals(q.ExecuteScalar(), 4)) throw new Exception("Rebound money lookup.");
        q.Parameters.Clear();
    }

    static void CheckIndexChoice(SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE Choices (K int NOT NULL, V int NOT NULL)");
        Execute(q, "INSERT INTO Choices VALUES (1,10)");
        Execute(q, "INSERT INTO Choices VALUES (2,20)");
        Execute(q, "CREATE UNIQUE INDEX AComposite ON Choices(K,V DESC)");
        Execute(q, "CREATE INDEX BRepeated ON Choices(K DESC)");
        Check(q, "SELECT V FROM Choices WHERE K=2", 20);
        Execute(q, "CREATE UNIQUE INDEX ZSingle ON Choices(K)");
        q.CommandText = "SELECT V FROM Choices WHERE K=@k";
        var key = q.Parameters.AddWithValue("@k", 1);
        if (!object.Equals(q.ExecuteScalar(), 10)) throw new Exception("Initial key lookup.");
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
#endif
        for (int i = 0; i < 32; i++)
        {
            int k = i % 3 + 1;
            key.Value = k;
            if (!object.Equals(q.ExecuteScalar(), k == 3 ? null : (object)(10 * k)))
                throw new Exception("Unexpected rebound key result.");
        }
#if NET8_0_OR_GREATER
        long bytes = (GC.GetAllocatedBytesForCurrentThread() - start) / 32;
        if (bytes > 8192) throw new Exception("Unique key plan allocated " + bytes);
#endif
        q.Parameters.Clear();
        Execute(q, "DROP INDEX Choices.ZSingle");
        Execute(q, "INSERT INTO Choices VALUES (1,30)");
        Check(q, "SELECT COUNT(*) FROM Choices WHERE K=1", 2);
        Check(q, "SELECT V FROM Choices WHERE K=1 AND V=30", 30);
    }

    static void CheckMembership(SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE ListValues (K int, S nvarchar(20), B varbinary(8))");
        foreach (var row in new[] { "1,'abc',0x01", "2,'ABC ',0x0100", "3,'x',0x02", "NULL,NULL,NULL" })
            Execute(q, "INSERT INTO ListValues VALUES (" + row + ")");
        const string count = "SELECT COUNT(*) FROM ListValues WHERE ";
        Check(q, count + "S IN ('aBc','q','r','s','t','u','v','w','z',NULL)", 2);
        Check(q, count + "S NOT IN ('aBc','q','r','s','t','u','v','w','z',NULL)", 0);
        Check(q, count + "NOT (K IN (1,1,1,4,5,6,7,8,9,10))", 2);
        Check(q, count + "K NOT IN (1,1,1,4,5,6,7,8,9,NULL) OR K IS NULL", 1);
        Check(q, count + "K IN (1,1,1,4,5,6,7,8,9,K)", 3);
        var value = q.Parameters.AddWithValue("@v", 1);
        const string bound = count + "K NOT IN (4,5,6,7,8,9,10,11,@v)";
        Check(q, bound, 2);
        value.Value = DBNull.Value;
        Check(q, bound, 0);
        value.Value = 4;
        Check(q, bound, 3);
        q.Parameters.Clear();
        const string binary = count + "B IN (0x01,0x03,0x04,0x05,0x06,0x07,0x08,0x09,0x10)";
        Check(q, binary, 2);
        Execute(q, "CREATE INDEX IXListBytes ON ListValues(B)");
        Check(q, binary, 1);
    }

    static void CheckKeySets(SqlCeCommand q)
    {
        const string list = "SELECT COUNT(*),MIN(Id),MAX(Id) FROM Entries WHERE Id IN (902,-700,4,4,NULL,3000)";
        const string either = "SELECT COUNT(*),MIN(Id),MAX(Id) FROM Entries WHERE V=1 OR V=-1 OR V=1";
        Check(q, list, 3, -700L, 902L);
        Check(q, either, 4, -2L, 3L);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Id IN (1,2) OR Id IN (2,3)", 3);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE (Id=1 OR Id=2) OR Id=3", 3);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Id IN (1,2) OR V=100", 4);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Id IN (1,2) AND V=0", 1);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE NOT (Id=1 OR Id=2)", 1998);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N IN (1000,NULL,1999)", 2);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N NOT IN (1000,NULL,1999)", 0);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N IN (SELECT N FROM Entries WHERE Id<12)", 12);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N NOT IN (SELECT N FROM Entries WHERE Id<12)", 0);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N NOT IN (SELECT N FROM Entries WHERE Id BETWEEN 0 AND 11)", 988);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N NOT IN (SELECT N FROM Entries WHERE Id>2000)", 2000);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE D IN (0.75,0.751,1.75)", 2);
        Check(q, "SELECT TOP (1) Id FROM Entries WHERE D IN (0.75,1.75)", 501L);
        Check(q, "SELECT TOP (1) Id FROM Entries WHERE D=0.75 OR D=1.75", 501L);
        Check(q, "SELECT TOP (1) Id FROM Entries WHERE D IN (0.75,1.75) ORDER BY Id", 500L);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE V IN (V,1)", 2000);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Id=1 OR Id=2 AND V=100 OR Id=3", 2);
        var key = q.Parameters.AddWithValue("@p", 2L);
        const string rebound = "SELECT COUNT(*) FROM Entries WHERE Id IN (1,@p,1)";
        Check(q, rebound, 2);
        key.Value = 1L;
        Check(q, rebound, 1);
        q.Parameters.Clear();
        var ids = new string[128];
        var amounts = new string[128];
        for (int i = 0; i < ids.Length; i++)
        {
            int n = i * 17 % ids.Length;
            ids[i] = (n * 15 - 990).ToString(System.Globalization.CultureInfo.InvariantCulture);
            amounts[i] = n.ToString(System.Globalization.CultureInfo.InvariantCulture) + ".75";
        }
        string sparse = "SELECT COUNT(*),MIN(Id),MAX(Id) FROM Entries WHERE Id IN (" +
            string.Join(",", ids) + ",NULL,-990)";
        string descending = "SELECT TOP (1) Id FROM Entries WHERE D IN (" + string.Join(",", amounts) + ")";
        Check(q, sparse, 128, -990L, 915L);
        Check(q, descending, 627L);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Bucket IN (" + string.Join(",", ids) + ",1,1,2)", 1500);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE " + "Id=" + string.Join(" OR Id=", ids), 128);
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, list, 3, -700L, 902L);
        Check(q, either, 4, -2L, 3L);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 192 * 1024) throw new Exception("Key lists scanned the heap: " + allocated);
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, sparse, 128, -990L, 915L);
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 512 * 1024) throw new Exception("Long key list scanned the heap: " + allocated);
#endif
    }

    static void CheckIntegerGroups(SqlCeCommand q)
    {
        const string query = "SELECT Bucket, COUNT(*), COUNT(N), MIN(Id), MAX(Id), MIN(N), MAX(N) FROM Entries ";
        Check(q, query + "GROUP BY Bucket HAVING COUNT(*)>500 ORDER BY Bucket", 1, 1000, 500, -500L, 499L, 1000, 1499);
        Check(q, query + "GROUP BY Bucket HAVING COUNT(N)=0", DBNull.Value, 500, 0, -1000L, -501L, DBNull.Value, DBNull.Value);
        Check(q, query + "WHERE Id BETWEEN -300 AND 300 GROUP BY Bucket HAVING COUNT(*)>500 ORDER BY Bucket",
            1, 601, 301, -300L, 300L, 1000, 1300);
        Check(q, query + "WHERE V BETWEEN -50 AND 50 GROUP BY Bucket", 1, 202, 102, -100L, 101L, 1000, 1101);
        Check(q, "SELECT Id, COUNT(*) FROM Entries WHERE Id BETWEEN -2 AND 2 GROUP BY Id HAVING MIN(N)=1001", 1L, 1);
        Check(q, "SELECT COUNT(*) FROM Entries GROUP BY Bucket HAVING COUNT(*)>999", 1000);
        Check(q, "SELECT Bucket, MAX(N) FROM Entries WHERE Id BETWEEN -300 AND 300 AND N>1200 GROUP BY Bucket", 1, 1300);
        foreach (int bound in new[] { 300, 580, 800 })
        foreach (bool reverse in new[] { false, true })
        {
            string filter = reverse ? "Id<" + bound + " AND Bucket<=2" : "Bucket<=2 AND Id<" + bound;
            string sql = "SELECT TOP (1) Bucket FROM Entries WHERE " + filter + " GROUP BY Bucket";
            int first = bound == 300 ? 1 : 2;
            Check(q, sql, first);
            foreach (var options in new[] { ResultSetOptions.None, ResultSetOptions.Scrollable })
            using (var r = q.ExecuteResultSet(options))
                if (!r.Read() || r.GetInt32(0) != first || r.Read()) throw new Exception(sql + " " + options);
        }
        Check(q, "SELECT TOP (1) Bucket FROM Entries WHERE Bucket<=2 AND Id<550 GROUP BY Bucket ORDER BY Bucket", 1);
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, query + "GROUP BY Bucket HAVING COUNT(*)>500 ORDER BY Bucket", 1, 1000, 500, -500L, 499L, 1000, 1499);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 192 * 1024) throw new Exception("Full grouping copied table rows: " + allocated);
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, query + "WHERE Id BETWEEN -300 AND 300 GROUP BY Bucket HAVING COUNT(*)>500 ORDER BY Bucket",
            1, 601, 301, -300L, 300L, 1000, 1300);
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 192 * 1024) throw new Exception("Range grouping copied table rows: " + allocated);
        Check(q, "SELECT Bucket, COUNT_BIG(N) FROM Entries GROUP BY Bucket HAVING COUNT_BIG(N)=0", DBNull.Value, 0L);
#endif
    }

    static void CheckSubqueryReads(SqlCeCommand q)
    {
        const string keys = "SELECT COUNT(*),MIN(Id),MAX(Id) FROM Entries WHERE Id IN " +
            "(SELECT Id FROM Entries WHERE N BETWEEN @low AND @high)";
        var low = q.Parameters.AddWithValue("@low", 1000);
        var high = q.Parameters.AddWithValue("@high", 1015);
        Check(q, keys, 16, 0L, 15L);
        low.Value = 1995;
        high.Value = 2005;
        Check(q, keys, 5, 995L, 999L);
        low.Value = 2001;
        Check(q, keys, 0, DBNull.Value, DBNull.Value);
        low.Value = 1000;
        high.Value = 1015;
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, keys, 16, 0L, 15L);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 192 * 1024) throw new Exception("Indexed subquery copied the table: " + allocated);
#endif
        q.Parameters.Clear();
        Check(q, "SELECT TOP (1) Id FROM Entries WHERE D IN " +
            "(SELECT D FROM Entries WHERE Id BETWEEN 500 AND 505)", 500L);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE V IN " +
            "(SELECT V FROM Entries WHERE Id IN (1,0,2,3))", 4);
        Check(q, "SELECT COUNT(*) FROM Entries x WHERE x.Id BETWEEN -2 AND 2 AND EXISTS " +
            "(SELECT 1 FROM Entries y WHERE y.Id=1 AND x.Id=0)", 1);
        Check(q, "SELECT COUNT(*) FROM Entries x WHERE x.Id BETWEEN -2 AND 2 AND x.Id IN " +
            "(SELECT y.Id FROM Entries y WHERE y.N BETWEEN 1000 AND 1010 AND y.Id=x.Id)", 3);
        Check(q, "SELECT COUNT(*) FROM Entries x WHERE x.Id BETWEEN -2 AND 2 AND x.Id IN " +
            "(SELECT x.Id FROM Entries y WHERE y.Id=1)", 5);
        const string correlated = "SELECT COUNT(*) FROM Entries x WHERE x.Id BETWEEN -5 AND 5 AND EXISTS " +
            "(SELECT 1 FROM Entries y WHERE y.Id=x.Id AND y.N IS NOT NULL)";
        Check(q, correlated, 6);
        Check(q, "SELECT COUNT(*) FROM Entries x WHERE x.Id BETWEEN -5 AND 5 AND NOT EXISTS " +
            "(SELECT 1 FROM Entries y WHERE x.N=y.N)", 5);
        Check(q, "SELECT COUNT(*) FROM Entries x WHERE x.Id BETWEEN -5 AND 5 AND EXISTS " +
            "(SELECT 1 FROM Entries y WHERE (y.N=x.N) OR y.Id=0)", 11);
        const string exists = "SELECT COUNT(*) FROM Entries x WHERE x.Id BETWEEN -5 AND 5 AND EXISTS " +
            "(SELECT 1 FROM Entries y WHERE ";
        Check(q, exists + "y.N<1000)", 0);
        Check(q, exists + "y.N>=1000 AND y.N<1001)", 11);
        Check(q, exists + "y.Bucket BETWEEN 2 AND 1)", 0);
        Check(q, exists + "y.Bucket=x.Bucket)", 11);
        Check(q, exists + "(y.Bucket=x.Bucket AND y.Id>500))", 0);
        Check(q, exists + "y.Bucket=x.N)", 0);
        Check(q, exists + "y.Bucket=x.Bucket AND y.Id=x.Id)", 11);
        const string residual = exists + "y.Bucket=x.Bucket AND y.R IS NOT NULL)";
        Check(q, residual, 11);
        Check(q, exists + "y.Bucket=x.Bucket AND y.R=500.75)", 0);
        Check(q, exists + "y.V BETWEEN -400 AND 400 AND y.R=0.75)", 11);
        Check(q, exists + "y.V BETWEEN -400 AND 400 AND y.R=499.75)", 0);
        Check(q, exists + "y.V BETWEEN -400 AND 400 AND y.R=300.75)", 11);
        Check(q, exists + "y.V BETWEEN -400 AND 400 AND y.R=-299.25)", 11);
        Check(q, exists + "y.V BETWEEN -400 AND 400 AND y.R=x.R)", 6);
        Check(q, exists + "y.V BETWEEN -400 AND 400 AND y.Id=x.Id)", 11);
        Check(q, exists + "x.Id=y.Id AND y.V BETWEEN 1 AND 400)", 5);
        Check(q, exists + "y.Id=500 AND y.Bucket=x.Bucket)", 0);
        Check(q, exists + "x.Bucket=y.Bucket AND y.Id=499)", 11);
        Check(q, exists + "y.Bucket=1 AND y.Id=x.Id AND y.N IS NULL)", 5);
        Check(q, exists + "y.Bucket=2 AND y.Id=499)", 0);
        Check(q, exists + "y.Id=499 AND y.Bucket=1)", 11);
        Check(q, exists + "y.D<0 AND y.Id=499)", 11);
        Check(q, exists + "y.D<0 AND y.Id=-1)", 0);
        Check(q, exists + "y.D<0 AND y.Id=500)", 0);
        Check(q, exists + "y.N BETWEEN 1000 AND 1500 AND y.V=x.V)", 6);
        Check(q, exists + "y.V=x.V AND y.N<1000)", 0);
        Check(q, exists + "y.V=-100 AND y.N BETWEEN 1100 AND 1300)", 11);
        Check(q, exists + "y.V=x.V GROUP BY y.V HAVING COUNT(*)>2)", 0);
        const string sweep = "SELECT COUNT(*) FROM Entries x WHERE EXISTS " +
            "(SELECT 1 FROM Entries y WHERE ";
        Check(q, sweep + "y.V=x.V)", 2000);
        Check(q, sweep + "y.N=x.N)", 1000);
        Check(q, sweep + "x.Id=y.Id)", 2000);
        Check(q, sweep + "y.V=x.V AND y.N IS NULL)", 1000);
        Check(q, sweep + "y.V=x.V AND y.N IS NOT NULL)", 1000);
        Check(q, sweep + "y.V=x.N)", 0);
        Check(q, sweep + "y.N=x.V)", 0);
        Check(q, sweep + "y.D=x.D)", 1000);
        Check(q, sweep + "y.V=x.V AND y.Id=101)", 2);
        // A single bucket spans many leaves. Test both sides of its
        // boundaries and a descending second component with NULL values.
        Check(q, sweep + "y.Bucket=x.Bucket AND y.Id>=499)", 1500);
        Check(q, sweep + "y.Bucket=x.Bucket AND y.Id>499)", 500);
        Check(q, sweep + "y.Bucket=x.Bucket AND y.Id<500)", 1000);
        Check(q, sweep + "y.Id BETWEEN 0 AND 499 AND x.Bucket=y.Bucket)", 1000);
        Check(q, sweep + "y.N=x.N AND y.V<=0)", 1000);
        Check(q, sweep + "y.N=x.N AND y.V<0)", 998);
        Check(q, sweep + "y.N=x.N AND y.V BETWEEN 0 AND 0)", 2);
        Check(q, sweep + "y.N=x.N AND y.V BETWEEN 1 AND 0)", 0);
        Execute(q, "CREATE INDEX IXBucketN ON Entries (Bucket,N DESC)");
        Check(q, sweep + "y.Bucket=x.Bucket AND y.N<1000)", 0);
        Check(q, sweep + "y.Bucket=x.Bucket AND y.N<=1000)", 1000);
        Check(q, sweep + "y.Bucket=x.Bucket AND y.N>1499)", 500);
        Check(q, sweep + "y.Bucket=x.Bucket AND y.N BETWEEN 1499 AND 1500)", 1500);
        Check(q, "SELECT COUNT(*) FROM Entries x WHERE NOT EXISTS " +
            "(SELECT 1 FROM Entries y WHERE y.Bucket=x.Bucket AND y.N>=1500)", 1500);
        Execute(q, "DROP INDEX Entries.IXBucketN");
#if NET8_0_OR_GREATER
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, correlated, 6);
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 384 * 1024) throw new Exception("Correlated lookup copied the table: " + allocated);
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, exists + "y.Bucket=x.Bucket)", 11);
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 128 * 1024) throw new Exception("EXISTS materialized duplicate keys: " + allocated);
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, exists + "y.Bucket=x.Bucket AND y.R IS NULL)", 11);
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 192 * 1024) throw new Exception("EXISTS sorted the entire range: " + allocated);
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, exists + "y.N BETWEEN 1100 AND 1900 AND y.V=x.V)", 0);
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 192 * 1024) throw new Exception("Covered EXISTS decoded table rows: " + allocated);
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, sweep + "y.V=x.V AND y.N IS NULL)", 1000);
        allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 1024 * 1024) throw new Exception("Correlated sweep rebuilt index probes: " + allocated);
#endif
    }

    static void CheckRangeReads(SqlCeCommand q)
    {
        const string point = "SELECT Id FROM Entries WHERE D=0.754";
        const string range = "SELECT Id FROM Entries WHERE D BETWEEN -0.254 AND 0.754 AND V=-250";
        const string repeated = "SELECT Id FROM Entries WHERE V=0 AND N=1001";
        const string laterKey = "SELECT V FROM Entries WHERE Bucket=1 AND Id=1";
        const string nullable = "SELECT V FROM Entries WHERE N IS NULL AND (Id=-1)";
        const string laterRange = "SELECT V FROM Entries WHERE F>0 AND Id>=500 AND Id<501";
        const string broad = "SELECT V FROM Entries WHERE V>=-499 AND N IS NOT NULL AND Id=500";
        const string narrower = "SELECT Id FROM Entries WHERE Bucket=1 AND D=-0.25";
        Check(q, point, 500L);
        Check(q, range, 500L);
        Check(q, repeated, 1L);
        Check(q, laterKey, 0);
        Check(q, nullable, 1);
        Check(q, laterRange, -250);
        Check(q, broad, -250);
        Check(q, narrower, 499L);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Bucket=1 AND Id=500", 0);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Bucket=1 AND Id=1 OR Id=500", 2);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Bucket=1 AND (Id=1 OR Id=2)", 2);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N IS NULL AND Id=1", 0);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE V=0 AND V<0", 0);
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, point, 500L);
        Check(q, range, 500L);
        Check(q, repeated, 1L);
        long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        if (bytes > 192 * 1024) throw new Exception("Selective reads scanned the heap: " + bytes);
        start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, laterKey, 0);
        Check(q, nullable, 1);
        Check(q, laterRange, -250);
        Check(q, broad, -250);
        Check(q, narrower, 499L);
        bytes = GC.GetAllocatedBytesForCurrentThread() - start;
        if (bytes > 224 * 1024) throw new Exception("Later predicates scanned the heap: " + bytes);
#endif
    }

    static void CheckRangeSummaries(SqlCeCommand q)
    {
        const string prefix = "SELECT COUNT(*),COUNT(Bucket),COUNT(Id),MIN(Bucket),MAX(Bucket) FROM Entries WHERE ";
        const string equal = prefix + "Bucket=1";
        const string upper = prefix + "Bucket<2";
        const string both = prefix + "Bucket<=2 AND Bucket>0";
        const string ascending = "SELECT COUNT(N),MIN(N),MAX(N) FROM Entries WHERE N BETWEEN 1000 AND 1800";
        Check(q, equal, 1000, 1000, 1000, 1, 1);
        Check(q, upper, 1000, 1000, 1000, 1, 1);
        Check(q, both, 1500, 1500, 1500, 1, 2);
        Check(q, ascending, 801, 1000, 1800);
        Check(q, prefix + "Bucket>1 AND Bucket<2", 0, 0, 0, DBNull.Value, DBNull.Value);
        Check(q, prefix + "Bucket BETWEEN 2 AND 1", 0, 0, 0, DBNull.Value, DBNull.Value);
        Check(q, prefix + "Bucket BETWEEN NULL AND 2", 0, 0, 0, DBNull.Value, DBNull.Value);
        Check(q, prefix + "(Bucket>=1 AND Id<0)", 500, 500, 500, 1, 1);
        Check(q, prefix + "Bucket>=1 AND (Bucket<=2 AND Id<0)", 500, 500, 500, 1, 1);
        Check(q, prefix + "Bucket=2 OR Id=-1000", 501, 500, 501, 2, 2);
        Check(q, prefix + "NOT (Bucket=1)", 500, 500, 500, 2, 2);
        Check(q, "SELECT COUNT(N),MIN(Id),MAX(Id) FROM Entries WHERE Bucket=1", 500, -500L, 499L);
        Check(q, "SELECT MIN(Bucket) FROM Entries WHERE Bucket>=1", 1);
        Check(q, "SELECT MAX(Bucket) FROM Entries WHERE Bucket>=1", 2);
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, equal, 1000, 1000, 1000, 1, 1);
        Check(q, upper, 1000, 1000, 1000, 1, 1);
        Check(q, both, 1500, 1500, 1500, 1, 2);
        Check(q, ascending, 801, 1000, 1800);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 192 * 1024) throw new Exception("Range aggregates materialized rows: " + allocated);
        Check(q, "SELECT COUNT_BIG(*),COUNT_BIG(Bucket) FROM Entries WHERE Bucket=2", 500L, 500L);
#endif
    }

    static void CheckNullableCounts(SqlCeCommand q)
    {
        const string counts = "SELECT COUNT(*),COUNT(N),COUNT(D),COUNT(F),COUNT(R),COUNT(EmptyValue) FROM Entries";
        const string missing = "SELECT COUNT(*),COUNT(Id),COUNT(N) FROM Entries WHERE N IS NULL";
        const string present = "SELECT COUNT(*),COUNT(D),MIN(D),MAX(D) FROM Entries WHERE NOT (D IS NULL)";
        Check(q, counts, 2000, 1000, 1000, 1000, 1000, 0);
        Check(q, missing, 1000, 1000, 0);
        Check(q, present, 1000, 1000, -499.25m, 499.75m);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE EmptyValue IS NOT NULL", 0);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Id IS NOT NULL", 2000);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Id IS NULL", 0);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE N IS NULL AND Id < -500", 500);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE Id < -500 OR N IS NOT NULL", 1500);
        Check(q, "SELECT COUNT(*) FROM Entries WHERE (N IS NULL AND D IS NOT NULL)", 0);
        Check(q, "SELECT COUNT(D),MIN(D),MAX(D) FROM Entries WHERE N IS NULL", 0, DBNull.Value, DBNull.Value);
        Check(q, "SELECT COUNT(N+1),COUNT(1) FROM Entries WHERE N IS NULL", 0, 1000);
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, counts, 2000, 1000, 1000, 1000, 1000, 0);
        Check(q, missing, 1000, 1000, 0);
        Check(q, present, 1000, 1000, -499.25m, 499.75m);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 128 * 1024) throw new Exception("Nullable counts scanned the heap: " + allocated);
        Check(q, "SELECT COUNT_BIG(N),COUNT_BIG(D),COUNT_BIG(EmptyValue) FROM Entries", 1000L, 1000L, 0L);
        Check(q, "SELECT COUNT_BIG(*),COUNT_BIG(N) FROM Entries WHERE N IS NULL", 1000L, 0L);
#endif
    }

    static void CheckNullableExtremes(SqlCeCommand q)
    {
        const string extrema = "SELECT MIN(N),MAX(N),MIN(D),MAX(D),MIN(F),MAX(F)," +
            "MIN(R),MAX(R),MIN(EmptyValue),MAX(EmptyValue) FROM Entries";
        object[] expected = { 1000, 1999, -499.25m, 499.75m, -499.25d, 499.75d,
            -499.25f, 499.75f, DBNull.Value, DBNull.Value };
        Check(q, extrema, expected);
#if NET8_0_OR_GREATER
        long start = GC.GetAllocatedBytesForCurrentThread();
        Check(q, extrema, expected);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        if (allocated > 128 * 1024) throw new Exception("Nullable extrema scanned the heap: " + allocated);
#endif
    }

    static void CheckBinaryExtremes(SqlCeCommand q)
    {
        Execute(q, "CREATE TABLE ByteValues (Id int, V varbinary(8))");
        foreach (var row in new[] { "1,0x01", "2,0x0100", "3,0x02", "4,0x0200", "5,NULL" })
            Execute(q, "INSERT INTO ByteValues VALUES (" + row + ")");
        foreach (var key in new[] { "V", "V DESC", "V DESC,Id" })
        {
            Execute(q, "CREATE INDEX IXBytes ON ByteValues (" + key + ")");
            foreach (var filter in new[] { "", " WHERE Id>0" })
            {
                bool padded = key.Contains("DESC") && (filter.Length == 0 || key.Contains("Id"));
                q.CommandText = "SELECT MIN(V),MAX(V) FROM ByteValues" + filter;
                using (var r = q.ExecuteReader())
                {
                    if (!r.Read() || BitConverter.ToString((byte[])r[0]) != (padded ? "01-00" : "01") ||
                        BitConverter.ToString((byte[])r[1]) != (padded ? "02-00" : "02") || r.Read())
                        throw new Exception("Binary extrema for " + key + filter);
                }
            }
            Execute(q, "DROP INDEX ByteValues.IXBytes");
        }
    }

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        try
        {
            using (var e = new SqlCeEngine(cs)) e.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                CheckTypedBounds(q);
                CheckIndexChoice(q);
                CheckMembership(q);
                CheckBinaryExtremes(q);
                CheckGroupRanges(db, q);
                Execute(q, "CREATE TABLE Entries (Id bigint NOT NULL PRIMARY KEY, V int NOT NULL, N int," +
                    " D numeric(12,2), F float, R real, EmptyValue int, Bucket int)");
                Execute(q, "CREATE INDEX IXV ON Entries (V DESC, Id)");
                Execute(q, "CREATE INDEX IXN ON Entries (N)");
                Execute(q, "CREATE INDEX IXNV ON Entries (N,V DESC)");
                Check(q, Summary, 0, 0, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
                Check(q, "SELECT COUNT(N) FROM Entries", 0);
                using (var tx = db.BeginTransaction())
                {
                    q.Transaction = tx;
                    Execute(q, "INSERT INTO Entries (Id,V,N) VALUES(-99,77,NULL)");
                    Check(q, Summary, 1, 1, -99L, -99L, 77, 77);
                    Check(q, Summary + " WHERE Id BETWEEN -100 AND 0", 1, 1, -99L, -99L, 77, 77);
                    Check(q, "SELECT COUNT(N), MIN(N), MAX(N) FROM Entries", 0, DBNull.Value, DBNull.Value);
                    tx.Rollback();
                }
                q.Transaction = null;
                Check(q, Summary, 0, 0, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
                using (var tx = db.BeginTransaction())
                {
                    q.Transaction = tx;
                    q.CommandText = "INSERT INTO Entries (Id,V,N,D,F,R,Bucket) VALUES(@i,@v,@n,@d,@f,@r,@b)";
                    var id = q.Parameters.AddWithValue("@i", 0L);
                    var v = q.Parameters.AddWithValue("@v", 0);
                    var n = q.Parameters.AddWithValue("@n", 0);
                    var d = q.Parameters.AddWithValue("@d", 0.25m);
                    var f = q.Parameters.AddWithValue("@f", 0.25d);
                    var r = q.Parameters.AddWithValue("@r", 0.25f);
                    var bucket = q.Parameters.AddWithValue("@b", 0);
                    for (int i = 0; i < 2000; i++)
                    {
                        id.Value = (long)i - 1000;
                        v.Value = 500 - i / 2;
                        n.Value = i < 1000 ? (object)DBNull.Value : i;
                        d.Value = i < 1000 ? (object)DBNull.Value : i - 1499.25m;
                        f.Value = i < 1000 ? (object)DBNull.Value : i - 1499.25d;
                        r.Value = i < 1000 ? (object)DBNull.Value : i - 1499.25f;
                        bucket.Value = i < 500 ? (object)DBNull.Value : i < 1500 ? 1 : 2;
                        q.ExecuteNonQuery();
                    }
                    q.Parameters.Clear();
                    Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
                    Check(q, "SELECT COUNT(N) FROM Entries", 1000);
                    tx.Commit(CommitMode.Immediate);
                }
                q.Transaction = null;
                Execute(q, "CREATE INDEX IXD ON Entries (D DESC,Id)");
                Execute(q, "CREATE INDEX IXF ON Entries (F)");
                Execute(q, "CREATE INDEX IXR ON Entries (R DESC)");
                Execute(q, "CREATE INDEX IXEmpty ON Entries (EmptyValue DESC,Id)");
                Execute(q, "CREATE INDEX IXBucket ON Entries (Bucket DESC,Id)");
                db.Close();
                db.Open();
                CheckNullableExtremes(q);
                CheckRangeReads(q);
                CheckKeySets(q);
                CheckSubqueryReads(q);
                CheckIntegerGroups(q);
                CheckNullableCounts(q);
                CheckRangeSummaries(q);
                Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
#if NET8_0_OR_GREATER
                long before = GC.GetAllocatedBytesForCurrentThread();
                Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (allocated > 128 * 1024) throw new Exception("Aggregate materialized heap: " + allocated);
#endif
                Check(q, "SELECT COUNT(N) FROM Entries", 1000);
                Check(q, "SELECT MIN(N) FROM Entries", 1000);
                Check(q, "SELECT MAX(N) FROM Entries", 1999);
                q.Parameters.AddWithValue("@a", -20L);
                q.Parameters.AddWithValue("@b", 20L);
                const string range = Summary + " WHERE Id >= @a AND Id < @b";
                Check(q, range, 40, 40, -20L, 19L, -9, 10);
#if NET8_0_OR_GREATER
                before = GC.GetAllocatedBytesForCurrentThread();
                Check(q, range, 40, 40, -20L, 19L, -9, 10);
                allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (allocated > 128 * 1024) throw new Exception("Range materialized heap: " + allocated);
#endif
                q.Parameters["@a"].Value = 15L;
                Check(q, range, 5, 5, 15L, 19L, -9, -7);
                q.Parameters.Clear();
                Check(q, "SELECT COUNT(*) FROM Entries WHERE Id >= -1000 AND Id <= 999", 2000);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE (Id >= -2 AND Id < 2) AND V=0", 2);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE Id BETWEEN 50 AND 3", 0);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE N >= 1995 AND N < 1999", 4);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE N BETWEEN NULL AND 5", 0);
                Check(q, Summary + " WHERE V > -3 AND V <= 1", 8, 8, -2L, 5L, -2, 1);
                Check(q, Summary + " WHERE V < 3 AND V >= 1", 4, 4, -4L, -1L, 1, 2);
                Check(q, Summary + " WHERE V BETWEEN 1 AND 2", 4, 4, -4L, -1L, 1, 2);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE Id > 15 AND Id < 15", 0);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE N < 1050", 50);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE N BETWEEN 1000 AND 1010", 11);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE Id < -990 OR Id > 996", 13);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE NOT (Id >= -995 AND Id <= 994)", 10);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE Id NOT BETWEEN -995 AND 994", 10);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE Id >= 990 AND (V = -499 OR V = -498)", 4);
                Check(q, "SELECT COUNT(*) FROM Entries WHERE Id >= 998 AND V <= 0", 2);
                Check(q, Summary + " WHERE Id >= 998", 2, 2, 998L, 999L, -499, -499);
                Check(q, "SELECT COUNT(*), MAX(Id) FROM Entries WHERE Id = 0", 1, 0L);
                Check(q, "SELECT MAX(-Id), COUNT(NULL) FROM Entries", 1000L, 0);
                Check(q, "SELECT MAX(Id) FROM Entries HAVING COUNT(*)=2000", 999L);
                using (var tx = db.BeginTransaction())
                {
                    q.Transaction = tx;
                    Execute(q, "UPDATE Entries SET V=12 WHERE Id >= 995 AND Id < 998");
                    Check(q, "SELECT COUNT(*) FROM Entries WHERE Id >= 995 AND V = 12", 3);
                    Execute(q, "DELETE FROM Entries WHERE Id=999");
                    Check(q, "SELECT COUNT(N),COUNT(D) FROM Entries", 999, 999);
                    Execute(q, "UPDATE Entries SET N=NULL,D=NULL WHERE Id=0");
                    Check(q, "SELECT COUNT(N),COUNT(D) FROM Entries", 998, 998);
                    Execute(q, "UPDATE Entries SET N=2,D=2 WHERE Id=-1");
                    Check(q, "SELECT COUNT(N),COUNT(D) FROM Entries", 999, 999);
                    Execute(q, "UPDATE Entries SET V=700 WHERE Id=-1000");
                    Check(q, Summary, 1999, 1999, -1000L, 998L, -499, 700);
                    tx.Rollback();
                }
                q.Transaction = null;
                Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
                CheckNullableCounts(q);
            }
        }
        finally { File.Delete(path); }
    }
}
