using System.Data;
using System.Data.SqlServerCe;

static class WindowTests
{
    internal static void Run(string? output)
    {
        string path = output ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            void Execute(string sql)
            {
                q.CommandText = sql;
                q.ExecuteNonQuery();
            }
            void Check(string sql, params object[] expected)
            {
                q.CommandText = sql;
                using var reader = q.ExecuteReader();
                int n = 0;
                while (reader.Read())
                    for (int i = 0; i < reader.FieldCount; i++, n++)
                        if (n >= expected.Length || !Equals(reader[i], expected[n]))
                            throw new Exception($"{sql} at {n} returned {reader[i]} ({reader.GetFieldType(i)})");
                if (n != expected.Length) throw new Exception("Wrong result size for " + sql);
            }
            Execute("CREATE TABLE Scores (Id int PRIMARY KEY, Team nvarchar(10), V int)");
            Execute("INSERT INTO Scores VALUES(1,'A',10)");
            Execute("INSERT INTO Scores VALUES(2,'a',20)");
            Execute("INSERT INTO Scores VALUES(3,'A',10)");
            Execute("INSERT INTO Scores VALUES(4,'B',NULL)");
            Execute("INSERT INTO Scores VALUES(5,'B',5)");
            Check("SELECT COUNT_BIG(*),COUNT_BIG(V),COUNT(*) FROM Scores", 5L, 4L, 5);
            Check("SELECT COUNT_BIG(*) FROM Scores WHERE Id<0", 0L);
            Check("SELECT COUNT_BIG(V) FROM Scores GROUP BY Team ORDER BY Team", 3L, 1L);
            Check("SELECT COUNT_BIG(*) OVER (ORDER BY Id) FROM Scores ORDER BY Id", 1L, 2L, 3L, 4L, 5L);
            Check("SELECT COUNT_BIG(V) OVER (PARTITION BY Team) FROM Scores ORDER BY Id", 3L, 3L, 3L, 1L, 1L);
            Check("SELECT DATEDIFF_BIG(ms,'1900-01-01','2020-01-01'),DATEDIFF_BIG(second,'2020-01-01','1900-01-01')",
                3786825600000L, -3786825600L);
            Check("SELECT DATEDIFF_BIG(year,'2023-12-31','2024-01-01'),DATEDIFF_BIG(day,NULL,0)," +
                "DATEDIFF_BIG(mcs,0,1),DATEDIFF_BIG(ns,1,0)", 1L, DBNull.Value, 86400000000L, -86400000000000L);
            foreach (string op in new[] { "DATEDIFF(ms", "DATEDIFF_BIG(ns" })
            {
                q.CommandText = "SELECT " + op + ",'1800-01-01','2200-01-01')";
                try { q.ExecuteScalar(); throw new Exception("Expected date overflow."); }
                catch (SqlCeException e) when (e.NativeError == 25901) { }
            }
            q.CommandText = "SELECT DATEDIFF_BIG(ms,@start,@end),DATEDIFF(ms,@start,@end)";
            q.Parameters.AddWithValue("@start", new DateTime(2020,1,1));
            q.Parameters.AddWithValue("@end", new DateTime(2020,1,2));
            using (var dates = q.ExecuteReader())
                if (dates.GetFieldType(0) != typeof(long) || dates.GetFieldType(1) != typeof(int) ||
                    !dates.Read() || dates.GetInt64(0) != 86400000L || dates.GetInt32(1) != 86400000)
                    throw new Exception("Date difference metadata");
            q.Parameters.Clear();
            Check("SELECT Id FROM Scores LIMIT 2 OFFSET 2", 3, 4);
            Check("SELECT Id FROM Scores ORDER BY Id DESC LIMIT 1,2", 4, 3);
            Check("SELECT Id FROM Scores LIMIT 0");
            Check("SELECT V FROM Scores INTERSECT SELECT V FROM Scores ORDER BY V", DBNull.Value, 5, 10, 20);
            Check("SELECT V FROM Scores EXCEPT SELECT V FROM Scores WHERE Id>=4 ORDER BY V", 10, 20);
            Check("SELECT 1 UNION SELECT 2 INTERSECT SELECT 2", 1, 2);
            Check("SELECT COUNT(*) FROM (SELECT Id FROM Scores EXCEPT SELECT 3 AS Id) u", 4);
            Check("SELECT a.Id,b.Id FROM Scores a FULL OUTER JOIN Scores b ON a.Id=b.Id+4 ORDER BY a.Id,b.Id LIMIT 2",
                DBNull.Value,2, DBNull.Value,3);
            Check("SELECT COUNT(*) FROM Scores a FULL JOIN Scores b ON a.V=b.V", 8);
            Check("SELECT COUNT(*) FROM (SELECT Id FROM Scores WHERE Id=9) a FULL JOIN Scores b ON a.Id=b.Id", 5);
            Check("SELECT (SELECT MAX(V) FROM Scores) FROM Scores WHERE Id=2", 20);
            Check("SELECT (SELECT b.V FROM Scores b WHERE b.Id=a.Id+1) FROM Scores a ORDER BY a.Id",
                20,10,DBNull.Value,5,DBNull.Value);
            Check("SELECT GROUP_CONCAT(V,'|') FROM Scores GROUP BY Team ORDER BY Team", "10|20|10", "5");
            Check("SELECT GROUP_CONCAT(V) FROM Scores WHERE Id=4", DBNull.Value);
            Check("WITH T AS (SELECT V FROM Scores), S(x) AS (SELECT MAX(V) FROM T) SELECT x FROM S", 20);
            Check("WITH RECURSIVE seq(x) AS (SELECT 1 UNION ALL SELECT x+1 FROM seq WHERE x<3) SELECT SUM(x) FROM seq", 6);
            Check("WITH RECURSIVE seq(x) AS (SELECT 1 UNION SELECT x FROM seq) SELECT COUNT(*) FROM seq", 1);
            Check("SELECT JSON_EXTRACT('{\"a\":[1,{\"x\":\"hello\"}]}','$.a[1].x'),JSON_EXTRACT('{}','$.absent')," +
                "JSON_EXTRACT('[null]','$[0]'),JSON_EXTRACT('{\"v\":7}','$.v')", "hello",DBNull.Value,DBNull.Value,"7");
            Execute("CREATE TABLE Changes (Id int PRIMARY KEY, V int)");
            Execute("DROP TABLE IF EXISTS MissingTable");
            Execute("CREATE TABLE IF NOT EXISTS Root(Id int IDENTITY PRIMARY KEY, Qty int DEFAULT 7)");
            Execute("CREATE INDEX RootQty ON Root(Qty)");
            Execute("INSERT INTO Root(Qty) VALUES (DEFAULT)");
            Execute("CREATE TABLE IF NOT EXISTS Root(Other int)");
            Check("SELECT Id, Qty FROM Root", 1,7);
            Execute("CREATE TABLE Referrer(K int REFERENCES Root(Id) ON DELETE CASCADE)");
            Execute("INSERT INTO Referrer VALUES(1)");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute("ALTER TABLE Root RENAME TO TemporaryName");
                Check("SELECT Qty FROM TemporaryName WHERE Id=1", 7);
                Execute("DELETE FROM TemporaryName WHERE Id=1");
                Check("SELECT COUNT(*) FROM Referrer", 0);
                tx.Rollback();
                q.Transaction = null;
            }
            Check("SELECT Qty FROM Root WHERE Id=1", 7);
            Check("SELECT COUNT(*) FROM Referrer", 1);
            try { Execute("ALTER TABLE Root RENAME TO Changes"); throw new Exception("Name collision accepted."); }
            catch (ArgumentException) { }
            Execute("CREATE VIEW Dependency AS SELECT Qty FROM [Root]");
            try { Execute("ALTER TABLE Root RENAME TO ParentTable"); throw new Exception("Dependent view ignored."); }
            catch (InvalidOperationException) { }
            Execute("DROP VIEW Dependency");
            Execute("DROP TABLE SqlCeManagedDefinitions");
            Execute("ALTER TABLE Root RENAME TO ParentTable");
            Execute("ALTER TABLE Referrer RENAME TO Ref");
            Execute("INSERT INTO ParentTable(Qty) VALUES(DEFAULT)");
            Check("SELECT Id FROM ParentTable WHERE Qty=7 ORDER BY Id", 1,2);
            Execute("CREATE TABLE SelfKey(Id int PRIMARY KEY, P int REFERENCES SelfKey(Id))");
            Execute("ALTER TABLE SelfKey RENAME TO RenamedSelf");
            Execute("INSERT INTO RenamedSelf VALUES (1,NULL),(2,1)");
            Check("SELECT P FROM RenamedSelf WHERE Id=2", 1);
            Execute("DROP TABLE IF EXISTS RenamedSelf");
            Execute("DROP TABLE IF EXISTS RenamedSelf");
            q.CommandText = "SELECT Id, Team, V AS Points INTO ScoreCopy FROM Scores WHERE Id<=3";
            if (q.ExecuteNonQuery() != 3) throw new Exception("SELECT INTO count.");
            Execute("SELECT Id INTO #Temp FROM ScoreCopy");
            Check("SELECT COUNT(*) FROM #Temp", 3);
            Check("SELECT Id, Team, Points FROM ScoreCopy ORDER BY Id", 1,"A",10,2,"a",20,3,"A",10);
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute("SELECT * INTO EmptyCopy FROM Scores WHERE Id<0");
                Check("SELECT COUNT(*) FROM EmptyCopy", 0);
                Execute("WITH Items AS (SELECT Id,V FROM Scores) SELECT Id,V+1 AS Qty INTO CteCopy FROM Items");
                Check("SELECT Qty FROM CteCopy WHERE Id=2", 21);
                q.Parameters.AddWithValue("@n", 12.34m);
                Execute("SELECT CAST(@n AS numeric(12,2)) AS Amount INTO Amounts");
                q.Parameters.Clear();
                Check("SELECT Amount FROM Amounts", 12.34m);
                Execute("SELECT Id INTO DistinctIds FROM Scores WHERE Id=1 UNION ALL SELECT Id FROM Scores WHERE Id=2");
                Check("SELECT COUNT(*) FROM DistinctIds", 2);
                try { Execute("SELECT Id,Id INTO BadCopy FROM Scores"); throw new Exception("Duplicate destination names."); }
                catch (ArgumentException) { }
                try { Execute("SELECT Id INTO ScoreCopy FROM Scores"); throw new Exception("Overwrote an existing table."); }
                catch (InvalidOperationException) { }
                Check("SELECT COUNT(*) FROM ScoreCopy", 3);
                Execute("CREATE TABLE BadCopy(K int)");
                try
                {
                    Execute("SELECT REPLICATE('界',Id*1250) AS A, REPLICATE('文',Id*1250) AS B " +
                        "INTO WideCopy FROM Scores WHERE Id<=2 ORDER BY Id");
                    throw new Exception("Oversized copy row accepted.");
                }
                catch (SqlCeException e) when (e.NativeError == 25027) { }
                Execute("CREATE TABLE WideCopy(K int)");
                Check("SELECT COUNT(*) FROM CteCopy", 5);
                tx.Rollback();
                q.Transaction = null;
            }
            Execute("CREATE TABLE EmptyCopy(K int)");
            Execute("DROP TABLE EmptyCopy");
            Check("INSERT INTO Changes VALUES(1,2),(2,3) RETURNING Id,V", 1,2,2,3);
            Check("INSERT INTO Changes VALUES(1,7),(3,4) ON CONFLICT(Id) DO UPDATE SET V=excluded.V RETURNING V", 7,4);
            Check("INSERT INTO Changes VALUES(1,9) ON CONFLICT(Id) DO NOTHING RETURNING V");
            Check("UPDATE Changes SET V=V+2 WHERE Id=2 RETURNING V", 5);
            Check("DELETE FROM Changes WHERE Id=3 RETURNING *", 3,4);
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Check("INSERT INTO Changes(Id,V) OUTPUT INSERTED.* VALUES(4,8),(5,9)", 4,8,5,9);
                Check("UPDATE Changes SET V=V+1 OUTPUT DELETED.V, INSERTED.V WHERE Id=4", 8,9);
                Check("UPDATE Changes SET V=0 OUTPUT INSERTED.* WHERE Id=10");
                q.CommandText = "UPDATE Changes SET V=NULL OUTPUT DELETED.V AS BeforeValue, INSERTED.V AS AfterValue WHERE Id=4";
                using (var r = q.ExecuteReader())
                    if (!r.Read() || r.GetName(0) != "BeforeValue" || r.GetName(1) != "AfterValue" ||
                        r.GetInt32(0) != 9 || !r.IsDBNull(1) || r.Read()) throw new Exception("OUTPUT aliases or values.");
                Check("DELETE FROM Changes OUTPUT DELETED.* WHERE Id=4", 4,DBNull.Value);
                foreach (string invalid in new[] { "DELETE FROM Changes OUTPUT INSERTED.Id",
                    "INSERT INTO Changes OUTPUT DELETED.Id VALUES (6,6)", "UPDATE Changes SET V=2 OUTPUT V" })
                {
                    try { Execute(invalid); throw new Exception("Invalid OUTPUT accepted."); }
                    catch (NotSupportedException) { }
                    catch (SqlCeException e) when (e.NativeError == 25501) { }
                }
                Check("SELECT COUNT(*) FROM Changes", 3);
                tx.Rollback();
                q.Transaction = null;
            }
            try { Execute("INSERT INTO Changes VALUES(3,1),(2,1)"); throw new Exception("Duplicate accepted."); }
            catch (SqlCeException e) when (e.NativeError == 25016) { }
            Check("SELECT COUNT(*) FROM Changes", 2);
            Execute("CREATE TABLE Deltas (K int, Amount int)");
            Execute("INSERT INTO Deltas VALUES (1,10),(9,20)");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.Parameters.AddWithValue("@add", 3);
                q.Parameters.AddWithValue("@min", 5);
                q.Parameters.AddWithValue("@key", 1);
                Check("UPDATE c SET c.V=c.V+d.Amount+? OUTPUT DELETED.V, INSERTED.V " +
                    "FROM Changes c JOIN Deltas d ON c.Id=d.K AND d.Amount>? WHERE c.Id=?", 7,20);
                q.Parameters.Clear();
                Check("UPDATE c SET V=0 OUTPUT INSERTED.Id FROM Changes AS c LEFT JOIN Deltas AS d " +
                    "ON c.Id=d.K WHERE d.K IS NULL", 2);
                Execute("INSERT INTO Deltas VALUES (1,15)");
                try
                {
                    Execute("UPDATE c SET V=d.Amount FROM Changes c JOIN Deltas d ON c.Id=d.K");
                    throw new Exception("Ambiguous UPDATE was accepted.");
                }
                catch (InvalidOperationException) { }
                Check("SELECT V FROM Changes ORDER BY Id", 20,0);
                Check("DELETE c OUTPUT DELETED.* FROM Changes c JOIN Deltas d ON d.K=c.Id WHERE d.Amount>0", 1,20);
                Check("SELECT COUNT(*) FROM Changes", 1);
                tx.Rollback();
                q.Transaction = null;
            }
            Check("SELECT V FROM Changes ORDER BY Id", 7,5);
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.Parameters.AddWithValue("@limit", 1);
                q.Parameters.AddWithValue("@value", 42);
                q.CommandText = "UPDATE TOP (?) Changes SET V=? WHERE V>0";
                if (q.ExecuteNonQuery() != 1) throw new Exception("UPDATE TOP count");
                q.Parameters.Clear();
                Check("SELECT COUNT(*) FROM Changes WHERE V=42", 1);
                Check("DELETE TOP (0) FROM Changes OUTPUT DELETED.V WHERE Id=2");
                Check("DELETE TOP (1) FROM Changes OUTPUT DELETED.V WHERE V=42", 42);
                Check("SELECT COUNT(*) FROM Changes", 1);
                tx.Rollback();
                q.Transaction = null;
            }
            Execute("CREATE TABLE Renamed (K int PRIMARY KEY, OldValue int DEFAULT 13)");
            Execute("CREATE INDEX IX_Value ON Renamed(OldValue)");
            Execute("ALTER TABLE Renamed RENAME COLUMN OldValue TO NewAmount");
            Execute("INSERT INTO Renamed(K) VALUES(1)");
            Check("SELECT NewAmount FROM Renamed", 13);
            using (var tx = db.BeginTransaction())
            {
                using var rename = new SqlCeCommand("ALTER TABLE Renamed RENAME COLUMN NewAmount TO Z", db, tx);
                rename.ExecuteNonQuery();
                tx.Rollback();
            }
            Check("SELECT NewAmount FROM Renamed", 13);
            const string metadata = "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='SqlCeManagedDefinitions'";
            Check(metadata, 0);
            using (var tx = db.BeginTransaction())
            {
                using var create = new SqlCeCommand("CREATE VIEW TemporaryView AS SELECT Id FROM Changes", db, tx);
                create.ExecuteNonQuery();
                create.CommandText = metadata;
                if (!Equals(create.ExecuteScalar(), 1)) throw new Exception("Missing private definition table.");
                tx.Rollback();
            }
            Check(metadata, 0);
            Execute("CREATE VIEW VisibleRows AS SELECT Id,V FROM Changes WHERE V>3");
            Execute("CREATE TRIGGER Echo AFTER INSERT ON Changes BEGIN UPDATE Changes SET V=NEW.V+10 WHERE Id=NEW.Id; END");
            db.Close();
            db.Open();
            try { Execute("CREATE TABLE VisibleRows(Id int)"); throw new Exception("Table shadowed a view."); }
            catch (InvalidOperationException e) when (e.Message == "Duplicate SQL object name.") { }
            try { Execute("DROP TABLE Changes"); throw new Exception("Trigger orphaned by DROP TABLE."); }
            catch (InvalidOperationException e) when (e.Message.StartsWith("Drop the triggers")) { }
            Execute("INSERT INTO Changes VALUES(3,1),(4,2)");
            Check("SELECT V FROM VisibleRows WHERE Id>=3 ORDER BY Id", 11,12);
            using (var tx = db.BeginTransaction())
            {
                using var change = new SqlCeCommand("DROP VIEW VisibleRows", db, tx);
                change.ExecuteNonQuery();
                change.CommandText = "DROP TRIGGER Echo";
                change.ExecuteNonQuery();
                tx.Rollback();
            }
            Execute("INSERT INTO Changes SELECT 5,3");
            Check("SELECT V FROM VisibleRows WHERE Id=5", 13);
            Execute("DROP TRIGGER Echo");
            Execute("DROP VIEW VisibleRows");
            Execute("CREATE TRIGGER RejectDuplicate AFTER INSERT ON Changes BEGIN UPDATE Changes SET Id=1 WHERE Id=NEW.Id; END");
            try { Execute("INSERT INTO Changes VALUES(6,1)"); throw new Exception("Trigger failure not propagated."); }
            catch (SqlCeException e) when (e.NativeError == 25016) { }
            Check("SELECT COUNT(*) FROM Changes WHERE Id=6", 0);
            Execute("DROP TRIGGER RejectDuplicate");
            Execute("CREATE VIEW ActiveRows AS SELECT Id,V FROM Changes");
            Execute("CREATE TRIGGER Adjust AFTER INSERT ON Changes BEGIN UPDATE Changes SET V=NEW.V+1 WHERE Id=NEW.Id; END");
            Execute("CREATE TABLE AuditChanges(V int)");
            Execute("CREATE TRIGGER RecordUpdate AFTER UPDATE ON Changes BEGIN " +
                "INSERT INTO AuditChanges VALUES (OLD.V); INSERT INTO AuditChanges VALUES (NEW.V); END");
            Execute("CREATE TRIGGER RecordDelete AFTER DELETE ON Changes BEGIN INSERT INTO AuditChanges VALUES (OLD.V); END");
            Execute("INSERT INTO Changes VALUES (100,70)");
            Execute("DELETE FROM Changes WHERE Id=100");
            Check("SELECT COUNT(*), SUM(V) FROM AuditChanges", 3, 212);
            const string order = " OVER (PARTITION BY Team ORDER BY V,Id)";
            const string peers = " OVER (PARTITION BY Team ORDER BY V)";
            Check("SELECT ROW_NUMBER()" + order + ",RANK()" + peers + ",DENSE_RANK()" + peers +
                ",NTILE(2)" + order + " FROM Scores ORDER BY Id",
                1L,1L,1L,1L, 3L,3L,2L,2L, 2L,1L,1L,1L, 1L,1L,1L,1L, 2L,2L,2L,2L);
            Check("SELECT LAG(V,1,-1)" + order + ",LEAD(V)" + order + " FROM Scores ORDER BY Id",
                -1,10, 10,DBNull.Value, 10,20, -1,5, DBNull.Value,DBNull.Value);
            Check("SELECT SUM(V)" + peers + ",COUNT(V)" + peers + ",COUNT(*)" + peers +
                " FROM Scores ORDER BY Id", 20,2,2, 40,3,3, 20,2,2, DBNull.Value,0,1, 5,1,2);
            const string frame = " OVER (ORDER BY Id ROWS BETWEEN 1 PRECEDING AND CURRENT ROW)";
            CheckNumericWindows(q, frame);
            Check("SELECT MIN(V)" + frame + ",MAX(V)" + frame + ",AVG(V)" + frame +
                " FROM Scores ORDER BY Id", 10,10,10, 10,20,15, 10,20,15, 10,10,10, 5,5,5);
            Check("SELECT TOP (2) Id,ROW_NUMBER() OVER (ORDER BY Id DESC) AS Seq FROM Scores " +
                "WHERE Id<>5 ORDER BY Seq DESC", 1,4L, 2,3L);
            Check("SELECT d.Id FROM (SELECT Id, ROW_NUMBER()" + order +
                " AS Seq FROM Scores) d WHERE d.Seq=1 ORDER BY d.Id", 1,4);
            Check("SELECT SUM(V), RANK() OVER (ORDER BY SUM(V) DESC) AS Seq FROM Scores " +
                "GROUP BY Team ORDER BY Seq", 40,1L, 5,2L);
            Check("SELECT ROW_NUMBER() OVER () FROM Scores WHERE Id=99");
            q.CommandText = "SELECT ROW_NUMBER() OVER (ORDER BY Id) FROM Scores";
            using (var schema = q.ExecuteReader(CommandBehavior.SchemaOnly))
                if (schema.Read() || schema.GetFieldType(0) != typeof(long)) throw new Exception("Window metadata");
            Execute("CREATE TABLE Ranked (Id int PRIMARY KEY, Seq bigint NOT NULL)");
            Execute("INSERT INTO Ranked SELECT Id, ROW_NUMBER()" + order + " FROM Scores");
            Check("SELECT Seq FROM Ranked WHERE Id=2", 3L);
            Execute("ALTER TABLE Ranked ADD CONSTRAINT CK_Positive CHECK (Seq > 0)");
            Execute("ALTER TABLE ScoreCopy ADD Doubled AS (Points * 2)");
            Check("SELECT Doubled FROM ScoreCopy WHERE Id=2", 40);
            Execute("CREATE INDEX IX_Double ON ScoreCopy(Points * 2)");
            Execute("CREATE INDEX IX_Big ON ScoreCopy(Id) WHERE Points >= 25");
            Check("SELECT Id FROM ScoreCopy WHERE Points*2=40", 2);
            Check("SELECT COUNT(*) FROM ScoreCopy WHERE Points>=25", 0);
        }
        finally { if (output == null) File.Delete(path); }
    }

    static void CheckNumericWindows(SqlCeCommand q, string frame)
    {
        void Execute(string sql)
        {
            q.CommandText = sql;
            q.ExecuteNonQuery();
        }
        void Numbers(string sql, params string?[] expected)
        {
            q.CommandText = sql;
            using var reader = q.ExecuteReader();
            int seen = 0;
            while (reader.Read())
                for (int i = 0; i < reader.FieldCount; i++)
                {
                    string? actual = reader.IsDBNull(i) ? null : reader.GetSqlDecimal(i).ToString();
                    if (reader.GetFieldType(i) != typeof(decimal) || actual != expected[seen++])
                        throw new Exception($"{sql} at {seen} returned {actual}");
                }
            if (seen != expected.Length) throw new Exception(sql);
        }
        const string a = "12345678.123456789012345678901234567890";
        const string b = "12345678.123456789012345678901234567891";
        const string unit = "0.000000000000000000000000000001";
        const string zero = "0.0000000000000000000";
        const string mean = "12345678.1234567890123456789";
        Execute("CREATE TABLE Precise (Id int PRIMARY KEY, Grp int, V numeric(38,30))");
        Execute("INSERT INTO Precise VALUES (1,1,NULL)");
        Execute($"INSERT INTO Precise VALUES (2,1,-{a})");
        Execute($"INSERT INTO Precise VALUES (3,1,{b})");
        Execute($"INSERT INTO Precise VALUES (4,2,{a})");
        Numbers("SELECT SUM(V)" + frame + ",AVG(V)" + frame + " FROM Precise ORDER BY Id",
            null, null, "-" + a, "-" + mean, unit, zero, "24691356.246913578024691357802469135781", mean);
        Numbers("SELECT SUM(V) OVER (PARTITION BY Grp),SUM(V) OVER (ORDER BY Grp) FROM Precise ORDER BY Id",
            unit, unit, unit, unit, unit, unit, a, b);
        Numbers("SELECT MIN(V)" + frame + ",MAX(V)" + frame + ",LAG(V,1,0)" + frame +
            " FROM Precise ORDER BY Id", null, null, "0.000000000000000000000000000000",
            "-" + a, "-" + a, null, "-" + a, b, "-" + a, a, b, b);
        Numbers("SELECT COALESCE(V, CAST(1 AS money)) FROM Precise WHERE Id=1",
            "1.000000000000000000000000000000");
        Execute("CREATE TABLE Totals (Id int, V numeric(38,30))");
        Execute("INSERT INTO Totals SELECT Id,SUM(V)" + frame + " FROM Precise");
        Numbers("SELECT V FROM Totals ORDER BY Id", null, "-" + a, unit, "24691356.246913578024691357802469135781");
        Execute("INSERT INTO Precise VALUES (5,2,99999999.0)");
        try
        {
            q.CommandText = "SELECT SUM(V) OVER () FROM Precise";
            using var reader = q.ExecuteReader();
            reader.Read();
            throw new Exception("Missing window sum overflow.");
        }
        catch (SqlCeException e) when (e.NativeError == 25901) { }
    }
}
