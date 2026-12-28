using System.Data.SqlServerCe;

static class MergeTests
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
            const string snapshot = "SELECT Id, Qty FROM Stock ORDER BY Id";
            const string source = "MERGE INTO Stock AS t USING Feed AS s ON t.Id=s.Id ";
            const string merge = source +
                "WHEN MATCHED AND s.Qty=0 THEN DELETE " +
                "WHEN MATCHED THEN UPDATE SET t.Qty=t.Qty+s.Qty " +
                "WHEN NOT MATCHED BY TARGET AND s.Qty>0 THEN INSERT (Id,Qty) VALUES(s.Id,s.Qty) " +
                "WHEN NOT MATCHED BY SOURCE AND t.Id>3 THEN DELETE;";
            Execute("CREATE TABLE Stock (Id int PRIMARY KEY, Qty int NOT NULL)");
            Execute("CREATE TABLE Feed (Id int, Qty int)");
            Execute("INSERT INTO Stock VALUES(1,10),(2,20),(3,30),(4,40)");
            Execute("INSERT INTO Feed VALUES(1,2),(2,0),(5,5),(6,0)");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute(merge, 4);
                Check(snapshot, 1,12,3,30,5,5);
                tx.Rollback();
                q.Transaction = null;
            }
            Check(snapshot, 1,10,2,20,3,30,4,40);
            Execute(merge, 4);
            db.Close();
            db.Open();
            Check(snapshot, 1,12,3,30,5,5);
            Execute(source + "WHEN MATCHED AND s.Id=7 THEN DELETE WHEN NOT MATCHED AND s.Id=1 THEN INSERT VALUES(s.Id,1)", 0);
            Execute("MERGE Stock USING (SELECT Id, Qty FROM Stock) s ON (s.Id=Stock.Id) " +
                "WHEN MATCHED THEN UPDATE SET Qty=s.Qty+1", 3);
            Check(snapshot, 1,13,3,31,5,6);
            Execute("INSERT INTO Feed VALUES(1,4)");
            try { Execute(merge); throw new Exception("Duplicate source modified one target twice."); }
            catch (InvalidOperationException e) when (e.Message.Contains("same target")) { }
            Check(snapshot, 1,13,3,31,5,6);
            Execute("DELETE FROM Feed");
            Execute("INSERT INTO Feed VALUES(1,2),(5,0),(8,1),(8,2)");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Execute("UPDATE Stock SET Qty=35 WHERE Id=3", 1);
                try { Execute(merge); throw new Exception("Duplicate inserts should fail."); }
                catch (SqlCeException e) when (e.NativeError == 25016) { }
                Check(snapshot, 1,13,3,35,5,6);
                tx.Commit();
                q.Transaction = null;
            }
            Check(snapshot, 1,13,3,35,5,6);
            q.Parameters.AddWithValue("@min", 5);
            q.Parameters.AddWithValue("@amount", 4);
            Execute(source + "WHEN NOT MATCHED BY SOURCE AND t.Id<@min THEN UPDATE SET Qty=Qty+@amount", 1);
            q.Parameters.Clear();
            Check(snapshot, 1,13,3,39,5,6);
            Execute("MERGE INTO Stock t USING (VALUES (1,9),(7,8)) AS s(Id,Qty) ON s.Id=t.Id " +
                "WHEN MATCHED THEN UPDATE SET Qty=s.Qty WHEN NOT MATCHED THEN INSERT VALUES(s.Id,s.Qty)", 2);
            Check(snapshot, 1,9,3,39,5,6,7,8);
            Execute("MERGE INTO Stock AS t USING (SELECT 1 AS Id, 25 AS Qty) AS s ON t.Id=s.Id " +
                "WHEN MATCHED THEN UPDATE SET Qty=s.Qty WHEN NOT MATCHED THEN INSERT (Id,Qty) VALUES(s.Id,s.Qty)", 1);
            Check(snapshot, 1,25,3,39,5,6,7,8);
            Execute("CREATE TABLE Named (Id int IDENTITY PRIMARY KEY, Label nvarchar(10) UNIQUE, Qty int DEFAULT 3)");
            Execute("MERGE Named t USING (VALUES ('Sun'),('Moon')) AS s(Label) ON t.Label=s.Label " +
                "WHEN NOT MATCHED THEN INSERT (Label) VALUES(s.Label)", 2);
            Execute("MERGE Named t USING (VALUES ('SUN'),('Star')) AS s(Label) ON t.Label=s.Label " +
                "WHEN MATCHED THEN UPDATE SET Qty=Qty+1 WHEN NOT MATCHED THEN INSERT VALUES(s.Label,DEFAULT) " +
                "WHEN NOT MATCHED BY SOURCE THEN DELETE", 3);
            Check("SELECT Id,Label,Qty FROM Named ORDER BY Id", 1,"Sun",4,3,"Star",3);
            foreach (var invalid in new[] {
                source + "WHEN MATCHED THEN DELETE WHEN MATCHED THEN UPDATE SET Qty=1",
                source + "WHEN MATCHED THEN INSERT VALUES (2,1)",
                source + "WHEN NOT MATCHED BY TARGET THEN DELETE",
                source + "WHEN NOT MATCHED BY SOURCE THEN UPDATE SET Qty=s.Qty",
                source + "WHEN MATCHED THEN UPDATE SET Qty=1,Qty=2",
                source + "WHEN MATCHED THEN DELETE; DELETE FROM Stock"
            })
            {
                try { Execute(invalid); throw new Exception("Accepted invalid MERGE: " + invalid); }
                catch (NotSupportedException) { }
                catch (SqlCeException e) when (e.NativeError == 25503) { }
            }
            Check(snapshot, 1,25,3,39,5,6,7,8);
        }
        finally { File.Delete(path); }
    }
}
