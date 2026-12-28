using System.Data.SqlServerCe;

static class TriggerExtensionTests
{
    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
            string cs = "Data Source=" + path;
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            void Execute(string sql, int? count = null)
            {
                q.CommandText = sql;
                int actual = q.ExecuteNonQuery();
                if (count.HasValue && actual != count)
                    throw new Exception($"Expected {count} affected rows, got {actual} for {sql}");
            }
            void Check(string sql, params object[] expected)
            {
                q.CommandText = sql;
                using var reader = q.ExecuteReader();
                int n = 0;
                while (reader.Read())
                    for (int i = 0; i < reader.FieldCount; i++, n++)
                        if (n >= expected.Length || !Equals(reader[i], expected[n]))
                            throw new Exception($"{sql} at {n} returned {reader[i]}");
                if (n != expected.Length) throw new Exception("Wrong result size for " + sql);
            }
            const string history = "SELECT Kind, Item, BeforeQty, AfterQty FROM History ORDER BY Seq";
            const string totals = "SELECT Added, Changed, Removed FROM Totals";
            const string items = "SELECT Id, Qty FROM Items ORDER BY Id";
            Execute("CREATE TABLE Items (Id int PRIMARY KEY, Qty int, Note nvarchar(80))");
            Execute("CREATE TABLE History (Seq int IDENTITY PRIMARY KEY, Kind int, Item int, BeforeQty int, AfterQty int, Note nvarchar(80))");
            Execute("CREATE TABLE Totals (Added int, Changed int, Removed int)");
            Execute("INSERT INTO Totals VALUES(0,0,0)");
            Execute("CREATE TRIGGER RecordNew AFTER INSERT ON Items FOR EACH ROW BEGIN " +
                "INSERT INTO History(Kind,Item,AfterQty,Note) VALUES(1,NEW.Id,NEW.Qty,NEW.Note); " +
                "UPDATE Totals SET Added=Added+1; END");
            Execute("CREATE TRIGGER RecordChange AFTER UPDATE ON Items BEGIN " +
                "INSERT INTO History(Kind,Item,BeforeQty,AfterQty,Note) VALUES(2,NEW.Id,OLD.Qty,NEW.Qty,OLD.Note); " +
                "UPDATE Totals SET Changed=Changed+1; END;");
            Execute("CREATE TRIGGER RecordRemoval AFTER DELETE ON Items BEGIN " +
                "INSERT INTO History(Kind,Item,BeforeQty) VALUES(3,OLD.Id,OLD.Qty); " +
                "UPDATE Totals SET Removed=Removed+1 END");
            db.Close();
            db.Open();
            Execute("INSERT INTO Items VALUES(1,10,'x''; DELETE FROM Totals; --'),(2,NULL,'b')", 2);
            Execute("UPDATE Items SET Qty=20,Note='changed' WHERE Id=1", 1);
            Execute("DELETE FROM Items WHERE Id=2", 1);
            Execute("UPDATE Items SET Qty=0 WHERE Id=2", 0);
            Check(totals, 2,1,1);
            Check(history, 1,1,DBNull.Value,10, 1,2,DBNull.Value,DBNull.Value, 2,1,10,20, 3,2,DBNull.Value,DBNull.Value);
            Check("SELECT Note FROM History WHERE Kind=2", "x'; DELETE FROM Totals; --");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute("UPDATE Items SET Qty=21", 1);
                Execute("DELETE FROM Items", 1);
                Check(totals, 2,2,2);
                tx.Rollback();
                q.Transaction = null;
            }
            Check(totals, 2,1,1);
            Check(items, 1,20);
            Execute("INSERT INTO Items SELECT 2,5,'b'", 1);
            Execute("MERGE Items AS t USING (VALUES (1,9),(3,7)) AS s(Id,Qty) ON t.Id=s.Id " +
                "WHEN MATCHED THEN UPDATE SET Qty=s.Qty WHEN NOT MATCHED THEN INSERT (Id,Qty) VALUES(s.Id,s.Qty) " +
                "WHEN NOT MATCHED BY SOURCE THEN DELETE", 3);
            Check(totals, 4,2,2);
            Check(items, 1,9,3,7);
            Execute("INSERT INTO Items(Id,Qty) VALUES(1,8) ON CONFLICT(Id) DO UPDATE SET Qty=excluded.Qty", 1);
            Check(totals, 4,3,2);
            Execute("UPDATE Items SET Qty=Qty+1", 2);
            Check(totals, 4,5,2);
            Check(items, 1,9,3,8);
            Execute("CREATE TRIGGER Fail AFTER DELETE ON Items BEGIN " +
                "DELETE FROM Totals; INSERT INTO Items(Id,Qty) VALUES(1,7); END");
            try { Execute("DELETE FROM Items WHERE Id=3"); throw new Exception("Trigger failure not propagated."); }
            catch (SqlCeException e) when (e.NativeError == 25016) { }
            Check(items, 1,9,3,8);
            Check(totals, 4,5,2);
            Check("SELECT COUNT(*) FROM History", 11);
            Execute("DROP TRIGGER Fail");
            Execute("CREATE TRIGGER FailChange AFTER UPDATE ON Items BEGIN " +
                "UPDATE Totals SET Added=99; INSERT INTO Items(Id,Qty) VALUES(3,8); END");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute("UPDATE Totals SET Added=10");
                try { Execute("UPDATE Items SET Qty=0"); throw new Exception("Trigger failure not propagated."); }
                catch (SqlCeException e) when (e.NativeError == 25016) { }
                Check(items, 1,9,3,8);
                Check(totals, 10,5,2);
                Check("SELECT COUNT(*) FROM History", 11);
                tx.Rollback();
                q.Transaction = null;
            }
            Execute("DROP TRIGGER FailChange");
            foreach (var sql in new[] {
                "CREATE TRIGGER Bad AFTER INSERT ON Items BEGIN UPDATE Totals SET Added=OLD.Id END",
                "CREATE TRIGGER Bad AFTER DELETE ON Items BEGIN UPDATE Totals SET Added=NEW.Id END",
                "CREATE TRIGGER Bad AFTER UPDATE ON Items BEGIN UPDATE Totals SET Added=1; DROP TABLE Items END",
                "CREATE TRIGGER Bad AFTER UPDATE ON Items BEGIN DELETE FROM SqlCeManagedDefinitions END",
                "CREATE TRIGGER Bad AFTER UPDATE ON Items BEGIN DELETE FROM Totals; COMMIT END",
                "CREATE TRIGGER Bad AFTER UPDATE ON Items BEGIN UPDATE Totals SET Changed=@p END" })
            {
                try { Execute(sql); throw new Exception("Unsafe trigger accepted: " + sql); }
                catch (NotSupportedException) { }
            }
            Check("SELECT COUNT(*) FROM SqlCeManagedDefinitions WHERE ObjectKind='TRIGGER'", 3);
            Check(totals, 4,5,2);
            Execute("DELETE FROM Items", 2);
            Check(totals, 4,5,4);
            Execute("CREATE TRIGGER Bump AFTER UPDATE ON Totals BEGIN UPDATE Totals SET Added=NEW.Added+1; END");
            Execute("INSERT INTO Items VALUES(8,1,'chained')", 1);
            Check(totals, 6,5,4);
        }
        finally { File.Delete(path); }
    }
}
