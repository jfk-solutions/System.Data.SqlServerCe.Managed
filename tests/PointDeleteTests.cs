using System.Data.SqlServerCe;
using System.Diagnostics;

internal static class PointDeleteTests
{
    internal static void Run(string path, bool encrypted)
    {
        BookmarkGaps(encrypted);
        DuplicateKeys(encrypted);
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
            // The missed lookup renews a stale primary key histogram. Verify
            // rollback first, then isolate the later point-only page checks.
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Delete("DELETE Entries WHERE Id=2000", 0);
                tx.Rollback();
                q.Transaction = null;
            }
            db.Close();
            if (!original.SequenceEqual(File.ReadAllBytes(path))) throw new Exception("Miss rollback changed file.");
            db.Open();
            Delete("DELETE Entries WHERE Id=2000", 0);
            db.Close();
            var refreshed = File.ReadAllBytes(path);
            if (original.SequenceEqual(refreshed)) throw new Exception("Missing delete statistics.");
            // The rollback check below reads the bigint secondary index.
            // Establish its statistics before recording the page baseline.
            db.Open();
            q.CommandText = "SELECT Id FROM Entries WHERE Code=9000001001";
            if (!Equals(q.ExecuteScalar(), 1001)) throw new Exception("Missing secondary key.");
            db.Close();
            original = File.ReadAllBytes(path);
            if (refreshed.SequenceEqual(original)) throw new Exception("Missing bigint statistics.");
            db.Open();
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
        // The secondary branch is unchanged. Only the primary branch,
        // two index leaves, heap leaf and table root are modified.
        PageComparison.CheckChanges(original, current, 5);
        IndexedUpdateTests.CheckRows(path, encrypted, false, false);
    }

    static void BookmarkGaps(bool encrypted)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + (encrypted ? ";Password=Updates123" : "");
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            void Execute(string sql)
            {
                q.CommandText = sql;
                q.ExecuteNonQuery();
            }
            Execute("CREATE TABLE Marks (Id int PRIMARY KEY)");
            for (int i = 0; i < 16; i++) Execute($"INSERT INTO Marks VALUES ({i})");
            q.CommandText = "SELECT Id FROM Marks ORDER BY Id";
            using var cursor = q.ExecuteResultSet(ResultSetOptions.Sensitive | ResultSetOptions.Scrollable);
            if (!cursor.ReadFirst()) throw new Exception("Missing first bookmark.");
            // Join two gaps, extend each side, remove both endpoints and
            // append a row. The original selection must never reuse a bookmark.
            foreach (int id in new[] { 5, 7, 6, 4, 8, 15, 0, 14, 1, 11 })
                Execute($"DELETE FROM Marks WHERE Id={id}");
            Execute("INSERT INTO Marks VALUES (16)");
            Execute("DELETE FROM Marks WHERE Id IN (3,12)");
            if (!cursor.ReadFirst()) throw new Exception("Missing surviving bookmarks.");
            var survivors = new List<int>();
            do survivors.Add(cursor.GetInt32(0)); while (cursor.Read());
            if (!survivors.SequenceEqual(new[] { 2, 9, 10, 13 }))
                throw new Exception("Stale bookmark after merging gaps: " + string.Join(",", survivors));
        }
        finally { File.Delete(path); }
    }

    static void DuplicateKeys(bool encrypted)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + (encrypted ? ";Password=Updates123" : "");
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "CREATE TABLE Labels (Id int PRIMARY KEY, Label nvarchar(96))";
            q.ExecuteNonQuery();
            q.CommandText = "CREATE INDEX IXLabel ON Labels(Label DESC)";
            q.ExecuteNonQuery();
            string Label(int i) => new string('a', 70) + (i / 4).ToString("D3");
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Labels VALUES (@id, @label)";
                var id = q.Parameters.AddWithValue("@id", 0);
                var label = q.Parameters.AddWithValue("@label", Label(0));
                for (int i = 0; i < 128; i++)
                {
                    id.Value = i;
                    label.Value = Label(i);
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
            q.Transaction = null;
            q.Parameters.Clear();
            // Remove the first, middle and last occurrence, then an entire
            // duplicate group. The adjacent compressed keys must survive.
            int[] removed = [0, 5, 11, 12, 14, 15, 13, 124, 127];
            foreach (int i in removed)
            {
                q.CommandText = $"DELETE FROM Labels WHERE Id={i}";
                if (q.ExecuteNonQuery() != 1) throw new Exception("Missing delete.");
            }
            db.Close();
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid index after duplicate deletes.");
            db.Open();
            using var direct = new SqlCeCommand("Labels", db)
                { CommandType = System.Data.CommandType.TableDirect, IndexName = "IXLabel" };
            using var rows = direct.ExecuteReader();
            var expected = Enumerable.Range(0, 128).Except(removed).ToHashSet();
            int previous = 32;
            while (rows.Read())
            {
                int id = rows.GetInt32(0);
                if (!expected.Remove(id) || id / 4 > previous || rows.GetString(1) != Label(id))
                    throw new Exception("Incorrect remaining compressed key.");
                previous = id / 4;
            }
            if (expected.Count != 0) throw new Exception("Missing remaining keys.");
        }
        finally { File.Delete(path); }
    }
}
