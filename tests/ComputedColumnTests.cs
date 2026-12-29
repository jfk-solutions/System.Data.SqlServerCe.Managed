using System.Data;
using System.Data.SqlServerCe;

internal static class ComputedColumnTests
{
    internal static void AfterNative(string path)
    {
        using var db = new SqlCeConnection("Data Source=" + path);
        db.Open();
        using var cmd = new SqlCeCommand("SELECT Doubled FROM ScoreCopy WHERE Id=2", db);
        if (!Equals(cmd.ExecuteScalar(), 60)) throw new Exception("Stale computed value after native update");
    }

    internal static void Run()
    {
        const string option = "System.Data.SqlServerCe.Managed.CreateComputedMetadata";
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
            void Expect(string sql, object expected, SqlCeTransaction? tx = null)
            {
                using var cmd = new SqlCeCommand(sql, db, tx);
                var actual = cmd.ExecuteScalar();
                if (!Equals(expected, actual)) throw new Exception($"Expected {expected}, got {actual} for {sql}");
            }
            void Reject(string sql)
            {
                try { Execute(sql); }
                catch (Exception e) when (e is NotSupportedException or SqlCeException or InvalidOperationException) { return; }
                throw new Exception($"Accepted {sql}");
            }
            AppContext.SetSwitch(option, false);
            const string create = "CREATE TABLE Lines (Id int PRIMARY KEY, Qty int, Price int, Total AS (Qty * Price))";
            Reject(create);
            Execute("CREATE TABLE #Local (V int, Total AS (V + 1))");
            Execute("INSERT INTO #Local VALUES (2)");
            Expect("SELECT Total FROM #Local", 3);
            Expect("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='SqlCeManagedDefinitions'", 0);
            AppContext.SetSwitch(option, true);
            Execute(create);
            AppContext.SetSwitch(option, false);
            Execute("INSERT INTO Lines VALUES (1,2,7),(2,NULL,3)");
            Expect("SELECT Total FROM Lines WHERE Id=1", 14);
            Expect("SELECT Total FROM Lines WHERE Id=2", DBNull.Value);
            Expect("SELECT SUM(l.Total) FROM Lines AS l", 14);
            using (var tx = db.BeginTransaction())
            {
                Execute("UPDATE Lines SET Qty=Price, Price=Qty+1 WHERE Id=1", tx);
                Expect("SELECT Total FROM Lines WHERE Id=1", 21, tx);
                Execute("UPDATE Lines SET Qty=Total WHERE Id=1", tx);
                Expect("SELECT Total FROM Lines WHERE Id=1", 63, tx);
                Execute("DELETE FROM Lines WHERE Id=1", tx);
                Expect("SELECT COUNT(*) FROM Lines", 1, tx);
                tx.Rollback();
            }
            Expect("SELECT Total FROM Lines WHERE Id=1", 14);
            Expect("SELECT COUNT(*) FROM Lines WHERE Total>10", 1);
            Execute("UPDATE Lines SET Qty=Total WHERE Total=14");
            Expect("SELECT Total FROM Lines WHERE Id=1", 98);
            Reject("UPDATE Lines SET Total=2");
            Reject("INSERT INTO Lines (Id,Total) VALUES (3,1)");
            Reject("ALTER TABLE Lines DROP COLUMN Price");
            Reject("ALTER TABLE Lines RENAME COLUMN Qty TO Units");
            Reject("ALTER TABLE Lines ADD Total int");
            Reject("ALTER TABLE Lines ADD Bad AS (GETDATE())");
            Reject("ALTER TABLE Lines ADD Bad AS (SELECT Price FROM Lines)");
            Reject("ALTER TABLE Lines ADD Bad AS (Price + @n)");
            Reject("ALTER TABLE Lines ADD Bad AS (Total + 1)");
            using (var tx = db.BeginTransaction())
            {
                Execute("ALTER TABLE Lines DROP COLUMN Total", tx);
                Execute("ALTER TABLE Lines ADD Total AS (Price + 1)", tx);
                Expect("SELECT Total FROM Lines WHERE Id=1", 8, tx);
                tx.Rollback();
            }
            db.Close();
            db.Open();
            Expect("SELECT Total FROM Lines WHERE Id=1", 98);
            Execute("ALTER TABLE Lines ADD [Price label] AS (CONCAT('Item ',Id))");
            Expect("SELECT [Price label] FROM Lines WHERE Id=2", "Item 2");
            using (var cmd = new SqlCeCommand("SELECT * FROM Lines ORDER BY Id", db))
            using (var reader = cmd.ExecuteReader())
                if (reader.FieldCount != 5 || !reader.Read() || reader.GetInt32(reader.GetOrdinal("Total")) != 98 ||
                    reader.GetString(reader.GetOrdinal("Price label")) != "Item 1") throw new Exception("Computed projection");
            Execute("SELECT Id,Total INTO #Copy FROM Lines");
            Expect("SELECT SUM(Total) FROM #Copy", 98);
            Execute("UPDATE l SET Qty=l.Total FROM Lines l JOIN #Copy c ON l.Id=c.Id WHERE c.Total=98");
            Expect("SELECT Total FROM Lines WHERE Id=1", 686);
            Execute("DELETE FROM Lines WHERE Total IS NULL");
            Expect("SELECT COUNT(*) FROM Lines", 1);
            Execute("DROP TABLE Lines");
            Expect("SELECT COUNT(*) FROM SqlCeManagedDefinitions WHERE ObjectKind='COMPUTED'", 0);
        }
        finally
        {
            AppContext.SetSwitch(option, original);
            File.Delete(path);
        }
    }
}
