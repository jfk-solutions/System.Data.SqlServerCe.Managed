using System.Data;
using System.Data.SqlServerCe;

static class HeapReaderTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void CheckNative(string fixture, string table, string options = "")
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        var original = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Fixtures", fixture));
        File.WriteAllBytes(path, original);
        try
        {
            using (var db = new SqlCeConnection("Data Source=" + path + options))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "SELECT Id FROM " + table;
                var ids = new List<int>();
                using (var reader = q.ExecuteReader())
                    while (reader.Read()) ids.Add(reader.GetInt32(0));
                Check(ids.Count > 0, "Empty native fixture.");
                q.CommandText = "SELECT COUNT(*), MIN(Id), MAX(Id) FROM " + table;
                using (var reader = q.ExecuteReader())
                    Check(reader.Read() && reader.GetInt32(0) == ids.Count && reader.GetInt32(1) == ids.Min() &&
                        reader.GetInt32(2) == ids.Max(), "Native aggregates.");
                q.CommandText = "SELECT Id FROM " + table + " WHERE Id BETWEEN -10 AND 42";
                using var range = q.ExecuteReader();
                foreach (var id in ids.Where(id => id >= -10 && id <= 42))
                    Check(range.Read() && range.GetInt32(0) == id, "Range order.");
                Check(!range.Read(), "Unexpected range row.");
            }
            Check(original.AsSpan().SequenceEqual(File.ReadAllBytes(path)), fixture + " changed after reading.");
        }
        finally { File.Delete(path); }
    }

    static void CheckRanges(SqlCeConnection db)
    {
        using var q = db.CreateCommand();
        const string bounds = " FROM Entries WHERE Id >= @first AND Id < @end";
        q.Parameters.AddWithValue("@first", 0);
        q.Parameters.AddWithValue("@end", 1000);
        q.CommandText = "SELECT Id" + bounds;
        using (var warm = q.ExecuteReader())
            Check(warm.Read() && warm.GetInt32(0) == 0, "Early range close.");
        long start = GC.GetAllocatedBytesForCurrentThread();
        using (var keys = q.ExecuteReader())
        {
            for (int i = 0; i < 1000; i++)
                Check(keys.Read() && keys.GetInt32(0) == i, "Missing forward range key.");
            Check(!keys.Read(), "Unexpected forward range key.");
        }
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(allocated < 64 * 1024, $"Typed integer range allocated {allocated} bytes.");
        q.CommandText = "SELECT Id, Payload, B" + bounds;
        using (var range = q.ExecuteReader())
        {
            for (int i = 0; i < 1000; i++)
                Check(range.Read() && range.GetInt32(0) == i && BitConverter.ToInt32((byte[])range[2]) == i &&
                    (i == 999 ? range.IsDBNull(1) : range.GetString(1).Length == 500), "Indexed range row " + i);
            Check(!range.Read(), "Extra range row.");
        }
        q.Parameters["@first"].Value = 15;
        q.Parameters["@end"].Value = 21;
        q.CommandText = "SELECT TOP (3) B, Id AS K, Id" + bounds;
        using (var range = q.ExecuteReader(CommandBehavior.SequentialAccess))
        {
            q.Parameters["@first"].Value = 20;
            object[] saved = new object[3];
            Check(range.Read() && range.GetValues(saved) == 3 && range["K"] is 15, "First forward range key.");
            using (var peer = q.ExecuteReader())
                Check(peer.Read() && peer.GetInt32(1) == 20 && !peer.Read(), "Independent forward range parameters.");
            for (int i = 16; i <= 17; i++)
                Check(range.Read() && range.GetInt32(1) == i && range.GetSqlInt32(2).Value == i &&
                    BitConverter.ToInt32((byte[])range[0]) == i, "Repeated forward range key.");
            Check(!range.Read() && !range.Read() && saved[1] is 15 && saved[2] is 15 &&
                BitConverter.ToInt32((byte[])saved[0]) == 15, "Forward range buffer escaped or TOP ignored.");
        }
        q.Parameters["@first"].Value = 15;
        q.CommandText = "SELECT TOP (3) B, Id AS K, Id" + bounds + " AND Id <> 16";
        using (var range = q.ExecuteReader(CommandBehavior.SequentialAccess))
        {
            q.Parameters["@first"].Value = 20;
            var saved = new object[3];
            Check(range.Read() && range.GetValues(saved) == 3 && range["K"] is 15, "Range metadata and first key.");
            foreach (int i in new[] { 17, 18 })
                Check(range.Read() && BitConverter.ToInt32((byte[])range[0]) == i &&
                    range.GetInt32(1) == i && range.GetSqlInt32(2).Value == i, "Projected range alias.");
            Check(!range.Read() && !range.Read() && saved[1] is 15 && saved[2] is 15 &&
                BitConverter.ToInt32((byte[])saved[0]) == 15, "Range buffer escaped or TOP ignored.");
        }
        q.Parameters["@first"].Value = 15;
        q.CommandText = "SELECT Id" + bounds;
        using (var one = q.ExecuteReader(CommandBehavior.SingleRow))
            Check(one.Read() && one.GetInt32(0) == 15 && !one.Read(), "SingleRow range.");
        q.CommandText = "SELECT B, Id, Id+1, B" + bounds + " ORDER BY Id DESC";
        using (var projected = q.ExecuteReader())
        {
            for (int i = 20; i >= 15; i--)
                Check(projected.Read() && projected.GetInt32(1) == i && projected.GetInt32(2) == i + 1 &&
                    BitConverter.ToInt32((byte[])projected[0]) == i && BitConverter.ToInt32((byte[])projected[3]) == i,
                    "Reordered range row " + i);
            Check(!projected.Read(), "Exclusive upper bound.");
        }
        q.CommandText = "SELECT DISTINCT Id, Id" + bounds;
        using var distinct = q.ExecuteReader();
        var seen = new HashSet<int>();
        while (distinct.Read())
            Check(seen.Add(distinct.GetInt32(0)) && distinct.GetInt32(0) == distinct.GetInt32(1), "Retained range key.");
        Check(seen.SetEquals(Enumerable.Range(15, 6)), "Missing distinct range keys.");
    }

    internal static void Run()
    {
        CheckNative("Indexed.sdf", "T");
        CheckNative("Chained.sdf", "Items");
        CheckNative("Protected.sdf", "Items", ";Password=RoundTrip123");
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "CREATE TABLE Numbers (A int, B int)";
            q.ExecuteNonQuery();
            foreach (string pair in new[] { "-7, 42", "NULL, -9", "8, NULL" })
            {
                q.CommandText = $"INSERT INTO Numbers VALUES ({pair})";
                q.ExecuteNonQuery();
            }
            q.CommandText = "SELECT B, A, B AS CopyB FROM Numbers";
            using (var numbers = q.ExecuteReader())
            {
                var saved = new object[3];
                Check(numbers.Read() && numbers.GetValues(saved) == 3 && numbers.GetInt32(1) == -7 &&
                    numbers.GetSqlInt32(2).Value == 42, "Reordered integer projection.");
                object head = numbers["B"];
                Check(numbers.Read() && numbers.IsDBNull(1) && numbers.GetSqlInt32(1).IsNull &&
                    numbers[1] is DBNull && numbers.GetInt32(2) == -9, "Null after integer.");
                Check(numbers.Read() && numbers.GetInt32(1) == 8 && numbers.IsDBNull(2) &&
                    numbers.GetValue(0) is DBNull, "Integer after null.");
                Check(head is 42 && saved[0] is 42 && saved[1] is -7 && saved[2] is 42, "Retained integer changed.");
            }
            q.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Payload nvarchar(600), B varbinary(8))";
            q.ExecuteNonQuery();
            q.CommandText = "SELECT Id FROM Entries";
            using (var empty = q.ExecuteReader())
                Check(!empty.Read(), "Empty scan.");
            const int count = 1000;
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Entries VALUES(@i,@p,@b)";
                var id = q.Parameters.AddWithValue("@i", 0);
                var payload = q.Parameters.AddWithValue("@p", new string('界', 500));
                var bytes = q.Parameters.AddWithValue("@b", new byte[4]);
                for (int i = 0; i < count; i++)
                {
                    id.Value = i;
                    bytes.Value = BitConverter.GetBytes(i);
                    if (i == count - 1) payload.Value = DBNull.Value;
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
            q.Transaction = null;
            q.Parameters.Clear();
            db.Close();
            // A small cache forces a scan across many spilled extents. A
            // second reader advances independently while the first is paused.
            using (var cold = new SqlCeConnection(cs + ";Max Buffer Size=256"))
            {
                cold.Open();
                using var first = new SqlCeCommand("SELECT Id FROM Entries", cold);
                using var second = new SqlCeCommand("SELECT Id FROM Entries", cold);
                using var a = first.ExecuteReader();
                using var b = second.ExecuteReader();
                Check(a.Read(), "Missing first row.");
                int head = a.GetInt32(0);
                long start = GC.GetAllocatedBytesForCurrentThread();
                int total = 0;
                while (b.Read()) total += b.GetInt32(0);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                Check(total == count * (count - 1) / 2 && bytes < 384 * 1024, $"Cold scan allocated {bytes}.");
                Check(head == a.GetInt32(0), "Peer advanced the current row.");
                while (a.Read()) total -= a.GetInt32(0);
                Check(total == head, "Peer changed a buffered leaf.");
            }
            long length = new FileInfo(path).Length;
            long opening = GC.GetAllocatedBytesForCurrentThread();
            db.Open();
            opening = GC.GetAllocatedBytesForCurrentThread() - opening;
            Check(opening < length + 384 * 1024, $"Open allocated {opening} bytes for a {length}-byte file.");
            CheckRanges(db);
            void CheckPeer(int key, string? expected)
            {
                using var peer = new SqlCeConnection(cs);
                long start = GC.GetAllocatedBytesForCurrentThread();
                peer.Open();
                long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
                Check(allocated < 64 * 1024, $"Peer rebuilt an open file ({allocated} bytes).");
                using var read = new SqlCeCommand($"SELECT Payload FROM Entries WHERE Id={key}", peer);
                Check(Equals(read.ExecuteScalar(), expected), "Peer attached to the wrong generation.");
            }
            CheckPeer(5, new string('界', 500));
            using (var point = new SqlCeCommand("SELECT [B] FROM Entries WHERE Id = @id;", db))
            {
                var id = point.Parameters.AddWithValue("@id", 1);
                point.Prepare();
                Check(BitConverter.ToInt32((byte[])point.ExecuteScalar()!) == 1, "Initial point value.");
                id.Value = 2;
                using var firstHit = point.ExecuteReader();
                id.Value = count;
                Check(point.ExecuteScalar() == null, "Missing key reused a previous result.");
                id.Value = DBNull.Value;
                Check(point.ExecuteScalar() == null, "NULL key matched.");
                point.Parameters.Clear();
                point.Parameters.AddWithValue("@id", 3);
                Check(BitConverter.ToInt32((byte[])point.ExecuteScalar()!) == 3, "Stale point parameter.");
                Check(firstHit.GetSchemaTable().Rows[0]["BaseColumnName"] is "B" && firstHit.Read() &&
                    BitConverter.ToInt32((byte[])firstHit[0]) == 2 && !firstHit.Read(), "Point reader isolation.");
                point.CommandText = "SELECT Id FROM Entries WHERE Id = ?";
                Check(point.ExecuteScalar() is 3 && point.ExecuteScalar() is 3, "Point projection changed.");
            }
            q.CommandText = "SELECT Id AS K FROM Entries";
            using (var first = q.ExecuteReader(CommandBehavior.SingleRow | CommandBehavior.KeyInfo))
            {
                Check(first.GetName(0) == "K" && (bool)first.GetSchemaTable().Rows[0]["IsKey"],
                    "Projected key metadata.");
                Check(first.Read() && (int)first["K"] == first.GetInt32(0) && !first.Read(), "SingleRow scan.");
            }
            long before = GC.GetAllocatedBytesForCurrentThread();
            int seen = 0;
            using (var ids = q.ExecuteReader())
                while (ids.Read()) seen += ids.GetInt32(0);
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(seen == count * (count - 1) / 2 && allocated < 256 * 1024, "Projection allocated " + allocated);

            q.CommandText = "SELECT Payload, B, Id FROM Entries";
            using var reader = q.ExecuteReader(CommandBehavior.SequentialAccess);
            using var bounded = new SqlCeCommand("SELECT Payload FROM Entries WHERE Id >= 4 AND Id < 7", db);
            using var prior = bounded.ExecuteReader();
            Check(prior.Read() && prior.GetString(0).Length == 500, "Missing first snapshot range row.");
            using (var tx = db.BeginTransaction())
            {
                using var change = new SqlCeCommand("UPDATE Entries SET Payload='local' WHERE Id=5", db, tx);
                Check(change.ExecuteNonQuery() == 1, "Update on a private page.");
                change.CommandText = "SELECT Payload FROM Entries WHERE Id=5";
                Check((string?)change.ExecuteScalar() == "local", "Private page is not visible in transaction.");
                tx.Rollback();
            }
            using (var lookup = new SqlCeCommand("SELECT Payload FROM Entries WHERE Id=5", db))
                Check(((string)lookup.ExecuteScalar()!).Length == 500, "Rollback modified the shared page.");
            using (var tx = db.BeginTransaction())
            {
                using var change = new SqlCeCommand("UPDATE Entries SET Payload='saved' WHERE Id=5", db, tx);
                Check(change.ExecuteNonQuery() == 1, "Single-row transaction.");
                long start = GC.GetAllocatedBytesForCurrentThread();
                tx.Commit(CommitMode.Deferred);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                Check(bytes < length, $"Deferred commit allocated {bytes} bytes for a {length}-byte file.");
            }
            CheckPeer(5, "saved");
            Check(prior.Read() && prior.GetString(0).Length == 500 && prior.Read() && !prior.Read(),
                "A later commit changed an active forward range.");
            // Include the prior deferred write in an immediate checkpoint.
            // A second checkpoint must also compare a sparse original correctly.
            foreach (int id in new[] { 95, 750 })
            {
                long begin = GC.GetAllocatedBytesForCurrentThread();
                using var tx = db.BeginTransaction();
                long refreshed = GC.GetAllocatedBytesForCurrentThread() - begin;
                Check(refreshed < 64 * 1024, $"Reloaded the last local commit ({refreshed} bytes).");
                using var change = new SqlCeCommand($"UPDATE Entries SET Payload='persisted' WHERE Id={id}", db, tx);
                Check(change.ExecuteNonQuery() == 1, "Immediate single-row transaction.");
                long start = GC.GetAllocatedBytesForCurrentThread();
                tx.Commit(CommitMode.Immediate);
                long bytes = GC.GetAllocatedBytesForCurrentThread() - start;
                Check(bytes < length, $"Immediate commit allocated {bytes} bytes for a {length}-byte file.");
                CheckPeer(id, "persisted");
            }
            using (var change = new SqlCeCommand("DELETE FROM Entries WHERE Id=500", db))
                Check(change.ExecuteNonQuery() == 1, "Delete while reading.");
            CheckPeer(500, null);
            var keys = new HashSet<int>();
            var buffer = new byte[4];
            var values = new object[3];
            while (reader.Read())
            {
                Check(reader.GetValues(values) == 3 && reader.GetBytes(1, 0, buffer, 0, 4) == 4, "Partial read.");
                int key = reader.GetInt32(2);
                Check(keys.Add(key) && BitConverter.ToInt32(buffer) == key && (int)values[2] == key, "Reused row buffer.");
                Check(key == count - 1 ? reader.IsDBNull(0) : reader.GetString(0).Length == 500, "Projected text.");
            }
            Check(keys.Count == count && !reader.Read() && !reader.NextResult(), "Snapshot changed during scan.");
            reader.Close();
            q.CommandText = "SELECT TOP (3) Id FROM Entries";
            using var top = q.ExecuteReader(CommandBehavior.CloseConnection);
            Check(top.Read() && top.Read() && top.Read() && !top.Read(), "TOP scan.");
            top.Close();
            Check(db.State == ConnectionState.Closed, "CloseConnection after scan.");
            db.Open();
            foreach (int id in new[] { 95, 750 })
            {
                q.CommandText = $"SELECT Payload FROM Entries WHERE Id={id}";
                Check((string?)q.ExecuteScalar() == "persisted", "Lost immediate write after reopen.");
            }
            q.CommandText = "SELECT Payload FROM Entries WHERE Id=5";
            Check((string?)q.ExecuteScalar() == "saved", "Lost committed update after delete and reopen.");
            if (OperatingSystem.IsWindows())
            {
                byte[] ReadFile()
                {
                    using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                    var bytes = new byte[stream.Length];
                    stream.ReadExactly(bytes);
                    return bytes;
                }
                var original = ReadFile();
                using var tx = db.BeginTransaction();
                using var change = new SqlCeCommand("UPDATE Entries SET Payload='retry' WHERE Id=5", db, tx);
                Check(change.ExecuteNonQuery() == 1, "Retryable update.");
                using (var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    try { ShadowCommitTests.WithReplacement(() => tx.Commit(CommitMode.Immediate)); throw new Exception("Replaced a locked database."); }
                    catch (UnauthorizedAccessException) { }
                    catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { }
                }
                Check(original.SequenceEqual(ReadFile()), "Failed commit changed the file.");
                tx.Commit(CommitMode.Immediate);
                db.Close();
                db.Open();
                Check((string?)q.ExecuteScalar() == "retry", "Retry lost the pending page.");
            }
        }
        finally { File.Delete(path); }
    }
}
