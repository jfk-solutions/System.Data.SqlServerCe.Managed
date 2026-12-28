using System.Data.SqlServerCe;
using System.Diagnostics;

internal static class PointWriteTests
{
    internal static void Run(string path, bool encrypted)
    {
        IndexedUpdateTests.Create(path, encrypted);
        string cs = "Data Source=" + path + (encrypted ? ";Password=Updates123" : "");
        // Establish the cold index statistics before measuring only the
        // physical pages changed by the two non-key updates.
        using (var warm = new SqlCeConnection(cs))
        {
            warm.Open();
            using var read = new SqlCeCommand("SELECT COUNT(*) FROM Entries", warm);
            if (!Equals(read.ExecuteScalar(), 2000)) throw new Exception("Missing rows before point updates.");
            read.CommandText = "SELECT Id FROM Entries WHERE Id=1001";
            if (!Equals(read.ExecuteScalar(), 1001)) throw new Exception("Missing point key.");
        }
        var original = File.ReadAllBytes(path);
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            void Update(string sql, int count = 1)
            {
                q.CommandText = sql;
                if (q.ExecuteNonQuery() != count) throw new Exception(sql);
            }
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Update("UPDATE Entries SET Label='too far' WHERE Id=2000", 0);
                Update("UPDATE Entries SET Label='filtered' WHERE (Id=5) AND Code=0", 0);
                Update("UPDATE Entries SET Code=9000003000 WHERE Id=3");
                Update("UPDATE Entries SET Label='moved' WHERE Code=9000003000");
                try
                {
                    Update("UPDATE Entries SET Id=7 WHERE Id=5");
                    throw new Exception("Duplicate key accepted.");
                }
                catch (SqlCeException e) when (e.NativeError == 25016) { }
                q.Parameters.AddWithValue("@value", new string('界', 2900));
                Update("UPDATE Entries SET Label=@value WHERE Id=5");
                q.Parameters.Clear();
                Update("UPDATE Entries SET Label='small' WHERE Id=5");
                q.CommandText = "SELECT Label FROM Entries WHERE Id=5";
                if ((string?)q.ExecuteScalar() != "small") throw new Exception("Lost spanning row.");
                tx.Rollback();
                q.Transaction = null;
            }
            (long Bytes, double Milliseconds) Measure(string key, bool spanning = false)
            {
                using var tx = db.BeginTransaction();
                q.Transaction = tx;
                var values = spanning ? new[] { new string('界', 2900), new string('文', 2900) } : Array.Empty<string>();
                if (spanning)
                {
                    q.Parameters.AddWithValue("@value", values[0]);
                    Update("UPDATE Entries SET Label=@value WHERE Id=1000");
                    q.Parameters.Clear();
                    q.Parameters.AddWithValue("@value", values[1]);
                }
                string label = spanning ? "@value" : "'short'";
                q.CommandText = $"UPDATE Entries SET Label={label} WHERE {key}=@id";
                var id = q.Parameters.AddWithValue("@id", 1000);
                q.ExecuteNonQuery();
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < 10; i++)
                {
                    if (spanning) q.Parameters["@value"].Value = values[i % 2];
                    id.Value = spanning ? 1000 : 1001 + i;
                    if (q.ExecuteNonQuery() != 1) throw new Exception("Wrong affected count.");
                }
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                if (spanning)
                {
                    q.CommandText = "SELECT Label FROM Entries WHERE Id=1000";
                    if (!Equals(q.ExecuteScalar(), values[1])) throw new Exception("Broken fragment chain.");
                    // Slot zero on the last page can belong to the preceding row.
                    q.CommandText = "SELECT Code FROM Entries WHERE Id=1001";
                    if (!Equals(q.ExecuteScalar(), 9000001001L)) throw new Exception("Primary pointer after continuation.");
                    q.CommandText = "SELECT Id FROM Entries WHERE Code=9000001001";
                    if (!Equals(q.ExecuteScalar(), 1001)) throw new Exception("Secondary pointer after continuation.");
                }
                tx.Rollback();
                q.Parameters.Clear();
                q.Transaction = null;
                return (bytes, elapsed);
            }
            var wideScan = Measure("Id+0", true);
            var widePoint = Measure("Id", true);
            Console.WriteLine($"Spanning updates encrypted={encrypted}: {widePoint.Bytes} vs {wideScan.Bytes} allocated bytes, " +
                $"{widePoint.Milliseconds:F1} vs {wideScan.Milliseconds:F1} ms.");
            if (widePoint.Bytes >= wideScan.Bytes) throw new Exception("Spanning update did not reduce allocations.");
            var scan = Measure("Id+0");
            var point = Measure("Id");
            Console.WriteLine($"Updates encrypted={encrypted}: {point.Bytes} vs {scan.Bytes} allocated bytes, " +
                $"{point.Milliseconds:F1} vs {scan.Milliseconds:F1} ms.");
            if (point.Bytes >= scan.Bytes) throw new Exception("Point update did not reduce allocations.");
            q.CommandText = "SELECT Label FROM Entries WHERE Id=1001";
            if (!Equals(q.ExecuteScalar(), "1001" + new string('x', 60)))
                throw new Exception("Rollback changed the committed page.");
            if (point.Bytes >= 10L * original.Length * 2)
                throw new Exception("Point update copied a second complete page set per statement.");
            Update("UPDATE Entries SET Label='short' WHERE Id=1001");
            q.Parameters.AddWithValue("@code", 9000001002L);
            q.Parameters.AddWithValue("@label", new string('Q', 78));
            Update("UPDATE Entries SET Label=@label WHERE Code=@code");
        }

        byte[] current = File.ReadAllBytes(path);
        PageComparison.CheckChanges(original, current, 1);
        IndexedUpdateTests.Check(path, encrypted, false);
    }
}
