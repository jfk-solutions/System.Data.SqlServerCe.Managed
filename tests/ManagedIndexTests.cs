using System.Data;
using System.Data.SqlServerCe;

internal static class ManagedIndexTests
{
    internal static void AfterNative(string path)
    {
        using var db = new SqlCeConnection("Data Source=" + path);
        db.Open();
        foreach (var filter in new[] { "Points * 2 = 60", "Id=2 AND Points>=25" })
        {
            using var cmd = new SqlCeCommand("SELECT Id FROM ScoreCopy WHERE " + filter, db);
            if (!Equals(cmd.ExecuteScalar(), 2)) throw new Exception("Stale index after native write");
        }
    }

    internal static void Run()
    {
        const string option = "System.Data.SqlServerCe.Managed.CreateIndexMetadata";
        AppContext.TryGetSwitch(option, out bool original);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            void Execute(string sql, SqlCeTransaction? tx = null)
            {
                using var cmd = new SqlCeCommand(sql, db, tx);
                cmd.ExecuteNonQuery();
            }
            void Expect(string sql, int expected, SqlCeTransaction? tx = null)
            {
                using var cmd = new SqlCeCommand(sql, db, tx);
                var actual = cmd.ExecuteScalar();
                if (!Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual} for {sql}");
            }
            void Plan(string where, string? name)
            {
                using var cmd = new SqlCeCommand("EXPLAIN QUERY PLAN SELECT Id FROM Items WHERE " + where, db);
                using var reader = cmd.ExecuteReader();
                if (!reader.Read()) throw new Exception("No query plan");
                string step = reader.GetString(3);
                if (name == null ? step.Contains("MANAGED INDEX") : !step.EndsWith("MANAGED INDEX " + name))
                    throw new Exception($"Unexpected plan '{step}' for {where}");
            }
            void Reject(string sql)
            {
                try { Execute(sql); }
                catch (Exception e) when (e is NotSupportedException or SqlCeException or InvalidOperationException or ArgumentException) { return; }
                throw new Exception($"Accepted {sql}");
            }
            AppContext.SetSwitch(option, false);
            Execute("CREATE TABLE Items (Id int PRIMARY KEY, V int, Flag int, Label nvarchar(30))");
            Execute("INSERT INTO Items VALUES (1,5,1,'Blue'),(2,5,0,'blue'),(3,8,1,'Red'),(4,NULL,1,NULL),(5,5,1,'red')");
            const string create = "CREATE INDEX IX_Live ON Items(V) WHERE Flag=1";
            Reject(create);
            AppContext.SetSwitch(option, true);
            Execute(create);
            AppContext.SetSwitch(option, false);
            Execute("CREATE INDEX IX_Total ON Items (V * 2 DESC)");
            Execute("CREATE INDEX IX_Label ON Items (LOWER(Label))");
            Plan("V=5 AND Flag=1", "IX_Live");
            Plan("Flag=1 AND V>=5", "IX_Live");
            Plan("Flag=1", "IX_Live");
            Plan("V=5", null);
            Plan("Flag=0 AND V=5", null);
            Plan("Flag=1 AND V=5 OR Id=2", null);
            Plan("V*2=10", "IX_Total");
            Plan("LOWER(Label)='blue'", "IX_Label");
            Expect("SELECT SUM(Id) FROM Items WHERE V=5 AND Flag=1", 6);
            Expect("SELECT SUM(Id) FROM Items WHERE Flag=1 AND V>=5", 9);
            Expect("SELECT SUM(Id) FROM Items WHERE Flag=1", 13);
            Expect("SELECT SUM(Id) FROM Items WHERE Flag=1 AND V=5 OR Id=2", 8);
            Expect("SELECT SUM(Id) FROM Items WHERE V*2<16", 8);
            Expect("SELECT SUM(Id) FROM Items WHERE V*2<=16", 11);
            Expect("SELECT SUM(Id) FROM Items WHERE V*2>10", 3);
            Expect("SELECT SUM(Id) FROM Items WHERE LOWER(Label)='blue'", 3);
            using (var q = new SqlCeCommand("SELECT SUM(Id) FROM Items WHERE V*2=@k", db))
            {
                q.Parameters.AddWithValue("@k", 10);
                if (!Equals(q.ExecuteScalar(), 8)) throw new Exception("First lookup");
                q.Parameters[0].Value = 16;
                if (!Equals(q.ExecuteScalar(), 3)) throw new Exception("Rebound lookup");
            }
            using (var tx = db.BeginTransaction())
            {
                Execute("UPDATE Items SET Flag=1 WHERE Id=2", tx);
                Expect("SELECT SUM(Id) FROM Items WHERE V=5 AND Flag=1", 8, tx);
                Execute("INSERT INTO Items VALUES (6,5,1,'Blue')", tx);
                Expect("SELECT SUM(Id) FROM Items WHERE V*2=10", 14, tx);
                Execute("DROP INDEX Items.IX_Live", tx);
                tx.Rollback();
            }
            Plan("V=5 AND Flag=1", "IX_Live");
            Expect("SELECT SUM(Id) FROM Items WHERE V=5 AND Flag=1", 6);
            using (var peer = new SqlCeConnection(cs))
            {
                peer.Open();
                using var update = new SqlCeCommand("UPDATE Items SET V=9 WHERE Id=1", peer);
                update.ExecuteNonQuery();
            }
            Expect("SELECT SUM(Id) FROM Items WHERE V=5 AND Flag=1", 5);
            Expect("SELECT SUM(Id) FROM Items WHERE V*2=18", 1);
            Reject("ALTER TABLE Items DROP COLUMN Flag");
            Reject("ALTER TABLE Items RENAME COLUMN V TO Other");
            Reject("CREATE INDEX IX_Random ON Items(RAND())");
            Reject("CREATE INDEX IX_Bad ON Items(Id) WHERE V=@v");
            Reject("CREATE INDEX IX_Live ON Items(Id)");
            Reject("CREATE UNIQUE INDEX IX_Bad ON Items(LOWER(Label))");
            Execute("DROP INDEX Items.IX_Live");
            Plan("V=5 AND Flag=1", null);
            Execute("ALTER TABLE Items DROP COLUMN Flag");
            db.Close();
            db.Open();
            Plan("V*2=18", "IX_Total");
            Expect("SELECT SUM(Id) FROM Items WHERE V*2=18", 1);
            Execute("SELECT Id,V INTO #Stage FROM Items");
            Execute("CREATE INDEX IX_Stage ON #Stage(V+1)");
            Expect("SELECT SUM(Id) FROM #Stage WHERE V+1=6", 7);
            Execute("CREATE TABLE Many (Id int PRIMARY KEY, Payload nvarchar(300))");
            using (var tx = db.BeginTransaction())
            {
                using var q = new SqlCeCommand("INSERT INTO Many VALUES (@id,@s)", db, tx);
                q.Parameters.AddWithValue("@id", 1);
                q.Parameters.AddWithValue("@s", new string('x', 240));
                for (int id = 1; id <= 4096; id++)
                {
                    q.Parameters[0].Value = id;
                    q.ExecuteNonQuery();
                }
                tx.Commit();
            }
            Execute("CREATE INDEX IX_Offset ON Many(Id + 1)");
            using (var plan = new SqlCeCommand("EXPLAIN QUERY PLAN SELECT Id FROM Many WHERE Id+1=4097", db))
            using (var reader = plan.ExecuteReader())
                if (!reader.Read() || !reader.GetString(3).EndsWith("MANAGED INDEX IX_Offset"))
                    throw new Exception("Whitespace changed expression matching");
            long before = GC.GetAllocatedBytesForCurrentThread();
            Expect("SELECT Id FROM Many WHERE Id+1=4097", 4096);
            long cold = GC.GetAllocatedBytesForCurrentThread() - before;
            before = GC.GetAllocatedBytesForCurrentThread();
            Expect("SELECT Id FROM Many WHERE Id+1=2048", 2047);
            long warm = GC.GetAllocatedBytesForCurrentThread() - before;
            if (warm > cold / 2) throw new Exception($"Managed index rebuilt on second read ({warm} vs {cold})");
            Console.WriteLine($"Managed index over 4096 rows, cold={cold} bytes, warm={warm} bytes.");
            Execute("DROP TABLE Many");
            Execute("DROP TABLE Items");
            Expect("SELECT COUNT(*) FROM SqlCeManagedDefinitions WHERE ObjectKind='INDEX'", 0);
        }
        finally
        {
            AppContext.SetSwitch(option, original);
            File.Delete(path);
        }
    }
}
