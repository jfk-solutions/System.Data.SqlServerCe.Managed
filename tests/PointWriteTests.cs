using System.Data.SqlServerCe;
using System.Diagnostics;

internal static class PointWriteTests
{
    internal static void Run(string path, bool encrypted)
    {
        IndexedUpdateTests.Create(path, encrypted);
        var original = File.ReadAllBytes(path);
        string cs = "Data Source=" + path + (encrypted ? ";Password=Updates123" : "");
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
            (long Bytes, double Milliseconds) Measure(string key)
            {
                using var tx = db.BeginTransaction();
                q.Transaction = tx;
                q.CommandText = $"UPDATE Entries SET Label='short' WHERE {key}=@id";
                var id = q.Parameters.AddWithValue("@id", 1000);
                q.ExecuteNonQuery();
                long before = GC.GetAllocatedBytesForCurrentThread();
                long start = Stopwatch.GetTimestamp();
                for (int i = 0; i < 10; i++)
                {
                    id.Value = 1001 + i;
                    if (q.ExecuteNonQuery() != 1) throw new Exception("Wrong affected count.");
                }
                double elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
                tx.Rollback();
                q.Parameters.Clear();
                q.Transaction = null;
                return (bytes, elapsed);
            }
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
        int changed = 0;
        for (int i = 0; i < original.Length; i += 4096)
            if (!original.AsSpan(i, 4096).SequenceEqual(current.AsSpan(i, 4096))) changed++;
        if (original.Length != current.Length || changed != 1)
            throw new Exception($"Expected exactly one changed heap page, got {changed}.");
        IndexedUpdateTests.Check(path, encrypted, false);
    }
}
