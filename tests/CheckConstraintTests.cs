using System.Data;
using System.Data.SqlServerCe;

internal static class CheckConstraintTests
{
    internal static void AfterNative(string path)
    {
        using var db = new SqlCeConnection("Data Source=" + path);
        db.Open();
        using var check = new SqlCeCommand("ALTER TABLE Ranked CHECK CONSTRAINT CK_Positive", db);
        try { check.ExecuteNonQuery(); throw new Exception("Missed external CHECK violation"); }
        catch (ConstraintException) { }
        using var repair = new SqlCeCommand("UPDATE Ranked SET Seq=6 WHERE Id=99", db);
        if (repair.ExecuteNonQuery() != 1) throw new Exception("Missing native row");
        check.ExecuteNonQuery();
    }

    internal static void Run()
    {
        const string option = "System.Data.SqlServerCe.Managed.CreateCheckMetadata";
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
            void Expect(string sql, int value)
            {
                using var cmd = new SqlCeCommand(sql, db);
                if (cmd.ExecuteScalar() is not int actual || actual != value)
                    throw new Exception($"Expected {value} for {sql}");
            }
            void Reject(string sql, SqlCeTransaction? tx = null)
            {
                try { Execute(sql, tx); }
                catch (ConstraintException) { return; }
                throw new Exception($"Accepted invalid change for {sql}");
            }

            Execute("CREATE TABLE #Limits (Id int PRIMARY KEY, V int CONSTRAINT CK_Min CHECK (V >= 0), CONSTRAINT CK_Max CHECK (V <= Id * 10))");
            Execute("INSERT INTO #Limits VALUES (1,NULL),(2,20)");
            Reject("INSERT INTO #Limits VALUES (3,1),(4,-2)");
            Reject("UPDATE #Limits SET V=15");
            Expect("SELECT COUNT(*) FROM #Limits", 2);
            Expect("SELECT SUM(V) FROM #Limits", 20);
            Reject("ALTER TABLE #Limits ADD CONSTRAINT CK_Invalid CHECK (V < 20)");
            Execute("ALTER TABLE #Limits ADD CONSTRAINT CK_Invalid CHECK (V <= 20)");
            Reject("INSERT INTO #Limits VALUES (3,25)");
            using (var tx = db.BeginTransaction())
            {
                Execute("ALTER TABLE #Limits DROP CONSTRAINT CK_Invalid", tx);
                Execute("INSERT INTO #Limits VALUES (3,25)", tx);
                tx.Rollback();
            }
            Reject("INSERT INTO #Limits VALUES (3,25)");
            Execute("ALTER TABLE #Limits DROP CONSTRAINT CK_Invalid");
            Execute("INSERT INTO #Limits VALUES (3,25)");
            Execute("ALTER TABLE #Limits CHECK CONSTRAINT ALL");
            Execute("DROP TABLE #Limits");
            Execute("CREATE TABLE #Limits (Id int CONSTRAINT CK_Min CHECK (Id BETWEEN 1 AND 10))");
            Reject("INSERT INTO #Limits VALUES (11)");
            Expect("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='SqlCeManagedDefinitions'", 0);

            AppContext.SetSwitch(option, false);
            try { Execute("CREATE TABLE Prices (Id int CHECK (Id > 0))"); throw new Exception("Created metadata without opt-in"); }
            catch (NotSupportedException) { }
            Expect("SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='Prices'", 0);
            AppContext.SetSwitch(option, true);
            Execute("CREATE TABLE Prices (Id int PRIMARY KEY, Price numeric(8,2) CHECK (Price >= 0), Qty int, CONSTRAINT CK_Order CHECK (Qty > 0 AND Price * Qty <= 100))");
            AppContext.SetSwitch(option, false);
            Execute("INSERT INTO Prices VALUES (1, 50, 2)");
            foreach (string invalid in new[] { "Qty > @p", "GETDATE() IS NOT NULL", "Qty IN (SELECT Id FROM Prices)" })
            {
                try { Execute("ALTER TABLE Prices ADD CHECK (" + invalid + ")"); throw new Exception("Invalid CHECK accepted"); }
                catch (NotSupportedException) { }
            }
            try { Execute("ALTER TABLE Prices RENAME COLUMN Qty TO Units"); throw new Exception("Orphaned CHECK"); }
            catch (InvalidOperationException) { }
            Reject("INSERT INTO Prices VALUES (2, -1, 3)");
            Reject("UPDATE Prices SET Qty=3");
            Execute("INSERT INTO Prices VALUES (2, -0.001, 3)");
            db.Close();
            db.Open();
            Reject("UPDATE Prices SET Qty=0 WHERE Id=2");
            using (var tx = db.BeginTransaction())
            {
                using var insert = new SqlCeCommand("INSERT INTO Prices VALUES (@id, 10, @qty)", db, tx);
                insert.Parameters.AddWithValue("@id", 3);
                insert.Parameters.AddWithValue("@qty", 5);
                insert.ExecuteNonQuery();
                insert.Parameters[0].Value = 4;
                insert.Parameters[1].Value = 11;
                try { insert.ExecuteNonQuery(); throw new Exception("Prepared insert bypassed CHECK"); }
                catch (ConstraintException) { }
                insert.Parameters[1].Value = 10;
                insert.ExecuteNonQuery();
                tx.Commit();
            }
            Expect("SELECT COUNT(*) FROM Prices", 4);
            using (var cmd = new SqlCeCommand("SELECT * FROM Prices", db))
            using (var rows = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                if (!rows.Read()) throw new Exception("Missing price");
                rows.SetInt32(2, 0);
                try { rows.Update(); throw new Exception("Cursor bypassed CHECK"); }
                catch (ConstraintException) { }
            }
            Execute("ALTER TABLE Prices CHECK CONSTRAINT CK_Order");
            Expect("SELECT COUNT(*) FROM Prices WHERE Qty=0", 0);
        }
        finally
        {
            AppContext.SetSwitch(option, original);
            File.Delete(path);
        }
    }
}
