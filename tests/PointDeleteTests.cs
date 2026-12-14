using System.Data.SqlServerCe;
using System.Diagnostics;

internal static class PointDeleteTests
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
            void Delete(string sql, int count = 1)
            {
                q.CommandText = sql;
                if (q.ExecuteNonQuery() != count) throw new Exception(sql);
            }
            Delete("DELETE Entries WHERE Id=2000", 0);
            Delete("DELETE Entries WHERE Id=5 AND Code=0", 0);
            (long Bytes, double Milliseconds) Measure(string key)
            {
                using var tx = db.BeginTransaction();
                q.Transaction = tx;
                q.CommandText = $"DELETE FROM Entries WHERE {key}=@id";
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
            Console.WriteLine($"Deletes encrypted={encrypted}: {point.Bytes} vs {scan.Bytes} allocated bytes, " +
                $"{point.Milliseconds:F1} vs {scan.Milliseconds:F1} ms.");
            if (point.Bytes >= scan.Bytes) throw new Exception("Point delete did not reduce allocations.");
            // The same connection keeps the original page buffers after
            // rollback. Check both an index lookup and a full heap scan.
            q.CommandText = "SELECT Id FROM Entries WHERE Code=9000001001";
            if (!Equals(q.ExecuteScalar(), 1001)) throw new Exception("Rollback changed secondary index.");
            q.CommandText = "SELECT COUNT(*) FROM Entries WHERE Id+0 >= 0";
            if (!Equals(q.ExecuteScalar(), 2000)) throw new Exception("Rollback changed heap.");
            db.Close();
            if (!original.SequenceEqual(File.ReadAllBytes(path))) throw new Exception("Rollback changed file.");
            db.Open();
            if (point.Bytes >= 10L * original.Length * 2)
                throw new Exception("Point delete copied a second complete page set per statement.");
            Delete("DELETE FROM Entries WHERE Id=1001");
            Delete("DELETE Entries WHERE Id=1001", 0);
            q.Parameters.AddWithValue("@code", 9000001002L);
            Delete("DELETE Entries WHERE Code=@code");
        }

        byte[] current = File.ReadAllBytes(path);
        int changed = 0;
        for (int i = 0; i < original.Length; i += 4096)
            if (!original.AsSpan(i, 4096).SequenceEqual(current.AsSpan(i, 4096))) changed++;
        if (original.Length != current.Length || changed != 6) throw new Exception($"Delete changed {changed} pages.");
        IndexedUpdateTests.CheckRows(path, encrypted, false, false);
    }
}
