using System.Data;
using System.Data.SqlServerCe;

internal static class TemporaryTableTests
{
    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            using var peer = new SqlCeConnection(cs);
            db.Open();
            peer.Open();
            object? Query(string sql, SqlCeTransaction? tx = null, SqlCeConnection? session = null)
            {
                using var cmd = new SqlCeCommand(sql, session ?? db, tx);
                return cmd.ExecuteScalar();
            }
            void Expect(string sql, int value, SqlCeTransaction? tx = null, SqlCeConnection? session = null)
            {
                if (Query(sql, tx, session) is not int actual || actual != value)
                    throw new Exception($"Expected {value} for {sql}");
            }
            void Reject(string sql)
            {
                try { Query(sql); }
                catch (Exception e) when (e is SqlCeException or NotSupportedException or InvalidOperationException) { return; }
                throw new Exception($"Unexpected success for {sql}");
            }

            Query("CREATE TABLE Items (Id int PRIMARY KEY, V int)");
            Query("INSERT INTO Items VALUES (1,10),(2,20)");
            Query("CREATE TABLE [#Stage] (Id int PRIMARY KEY)");
            Query("INSERT INTO [#Stage] VALUES (99)");
            byte[] ReadFile()
            {
                using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                byte[] bytes = new byte[stream.Length];
                stream.ReadExactly(bytes);
                return bytes;
            }
            var original = ReadFile();
            Query("CREATE TABLE #Stage (Id int PRIMARY KEY, V int DEFAULT 3)");
            Query("CREATE INDEX IX ON #Stage(V)");
            Query("INSERT INTO #Stage (Id) VALUES (1)");
            using (var cmd = new SqlCeCommand("INSERT INTO #Stage VALUES (2,@v)", db))
            {
                cmd.Parameters.AddWithValue("@v", 7);
                cmd.ExecuteNonQuery();
            }
            Reject("INSERT INTO #Stage VALUES (3,1),(1,4)");
            Expect("SELECT SUM(V) FROM #Stage", 10);
            Expect("SELECT Id FROM [#Stage]", 99);
            Query("CREATE TABLE #Stage (Id int)", session: peer);
            Expect("SELECT COUNT(*) FROM #Stage", 0, session: peer);
            Expect("SELECT SUM(i.V) FROM Items i JOIN #Stage s ON s.Id=i.Id", 30);
            Query("UPDATE s SET V=i.V FROM #Stage s JOIN Items i ON s.Id=i.Id");
            Expect("SELECT SUM(V) FROM #Stage", 30);
            Query("SELECT Id INTO #Batch FROM Items");
            Query("INSERT INTO #Batch SELECT Id FROM #Stage");
            Expect("SELECT COUNT(*) FROM #Batch", 4);
            Reject("ALTER TABLE #Batch RENAME TO Persistent");
            Reject("ALTER TABLE Items RENAME TO #Moved");
            Reject("DELETE #Stage FROM [#Stage]");
            Reject("SET IDENTITY_INSERT #Stage ON");
            Query("WITH C AS (SELECT Id FROM Items) SELECT Id INTO #FromCte FROM C");
            Expect("SELECT COUNT(*) FROM #FromCte", 2);
            Query("ALTER TABLE #Batch RENAME TO #Renamed");
            Query("DROP TABLE IF EXISTS #Renamed");
            Query("CREATE TABLE #Seq (Id int IDENTITY PRIMARY KEY, V ntext)");
            Query("INSERT INTO #Seq(V) VALUES (NULL),('hello')");
            Expect("SELECT MAX(Id) FROM #Seq", 2);
            using (var tx = db.BeginTransaction())
            {
                Query("DELETE FROM #Stage WHERE Id=2", tx);
                Query("SAVEPOINT s", tx);
                Query("DROP TABLE #Stage", tx);
                Query("ROLLBACK TO s", tx);
                Expect("SELECT COUNT(*) FROM #Stage", 1, tx);
                tx.Rollback();
            }
            Expect("SELECT COUNT(*) FROM #Stage", 2);
            using (var a = db.BeginTransaction())
            using (var b = db.BeginTransaction())
            {
                Query("UPDATE #Stage SET V=4 WHERE Id=1", a);
                Query("UPDATE #Stage SET V=8 WHERE Id=1", b);
                Query("UPDATE Items SET V=9 WHERE Id=1", b);
                a.Commit();
                try { b.Commit(); throw new Exception("Stale temporary image committed"); }
                catch (DBConcurrencyException) { b.Rollback(); }
            }
            Expect("SELECT V FROM #Stage WHERE Id=1", 4);
            Expect("SELECT V FROM Items WHERE Id=1", 10);
            if (!ReadFile().SequenceEqual(original)) throw new Exception("Temporary changes reached the SDF");
            Query("SELECT Id INTO Published FROM #Stage");
            Query("INSERT INTO Published SELECT Id FROM #Stage");
            db.Close();
            db.Open();
            Reject("SELECT Id FROM #Stage");
            Expect("SELECT Id FROM [#Stage]", 99);
            Expect("SELECT COUNT(*) FROM Published", 4);
        }
        finally { File.Delete(path); }
    }
}
