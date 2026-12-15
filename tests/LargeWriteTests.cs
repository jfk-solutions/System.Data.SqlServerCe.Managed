using System.Data.SqlServerCe;
using System.Diagnostics;

internal static class LargeWriteTests
{
    internal static void Run(string? output = null)
    {
        FailedSpill();
        foreach (bool encrypted in new[] { false, true })
        {
            HeapSpill(encrypted);
            string path = (output ?? Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString())) +
                (encrypted ? ".batch-secure.sdf" : ".batch.sdf");
            try { Write(path, encrypted); }
            finally { if (output == null) File.Delete(path); }
        }
    }

    static void HeapSpill(bool encrypted)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = $"Data Source={path};Max Buffer Size=256" + (encrypted ? ";Password=BatchTest123" : "");
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "CREATE TABLE Spans (Id int PRIMARY KEY, Payload varbinary(6000))";
            q.ExecuteNonQuery();
            // More keys than two index leaves can hold. The first seek
            // after the write must still find a leaf whose buffer was reused.
            const int count = 1536;
            byte[] data = new byte[5300];
            new Random(87).NextBytes(data);
            void CheckRows()
            {
                q.CommandText = "SELECT Id, Payload FROM Spans ORDER BY Id";
                using var reader = q.ExecuteReader();
                for (int i = 0; i < count; i++)
                {
                    BitConverter.TryWriteBytes(data, i);
                    if (!reader.Read() || reader.GetInt32(0) != i || !data.AsSpan().SequenceEqual((byte[])reader.GetValue(1)))
                        throw new Exception($"Incorrect spilled record {i}.");
                }
                if (reader.Read()) throw new Exception("Unexpected spilled record.");
            }
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Spans VALUES (@i, @p)";
                var id = q.Parameters.AddWithValue("@i", 0);
                var value = q.Parameters.AddWithValue("@p", data);
                for (int i = 0; i < count; i++)
                {
                    id.Value = i;
                    BitConverter.TryWriteBytes(data, i);
                    value.Value = data;
                    q.ExecuteNonQuery();
                }
                q.Parameters.Clear();
                q.CommandText = "SELECT Payload FROM Spans WHERE Id=17";
                BitConverter.TryWriteBytes(data, 17);
                if (q.ExecuteScalar() is not byte[] stored || !data.AsSpan().SequenceEqual(stored))
                    throw new Exception("Incorrect first leaf after index growth.");
                q.CommandText = "SAVEPOINT filled";
                q.ExecuteNonQuery();
                CheckRows();
                q.CommandText = "DELETE FROM Spans WHERE Id=17";
                if (q.ExecuteNonQuery() != 1) throw new Exception("Missing spilled row.");
                q.CommandText = "ROLLBACK TO filled";
                q.ExecuteNonQuery();
                tx.Commit(CommitMode.Immediate);
            }
            q.Transaction = null;
            db.Close();
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid spilled heap.");
            db.Open();
            CheckRows();
        }
        finally { File.Delete(path); }
    }

    static void FailedSpill()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = $"Data Source={path};Max Buffer Size=256;Temp File Directory={path}.missing";
        using var engine = new SqlCeEngine(cs);
        engine.CreateDatabase();
        try
        {
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "CREATE TABLE Blobs (Id int PRIMARY KEY, Payload image)";
            q.ExecuteNonQuery();
            db.Close();
            var before = File.ReadAllBytes(path);
            db.Open();
            using var tx = db.BeginTransaction();
            q.Transaction = tx;
            q.CommandText = "INSERT INTO Blobs VALUES (1, @data)";
            q.Parameters.AddWithValue("@data", new byte[1024 * 1024]);
            try { q.ExecuteNonQuery(); throw new Exception("Unavailable temporary storage ignored."); }
            catch (DirectoryNotFoundException) { }
            try { tx.Commit(CommitMode.Immediate); throw new Exception("Partial write committed."); }
            catch (InvalidOperationException) { }
            tx.Rollback();
            db.Close();
            if (!before.AsSpan().SequenceEqual(File.ReadAllBytes(path)) || !engine.Verify(VerifyOption.Enhanced))
                throw new Exception("Failed spill changed the database.");
        }
        finally { File.Delete(path); }
    }

    static void Write(string path, bool encrypted)
    {
        const int count = 24;
        string cs = $"Data Source={path};Max Buffer Size=256;Max Database Size=26" + (encrypted ? ";Password=BatchTest123" : "");
        using var engine = new SqlCeEngine(cs);
        engine.CreateDatabase();
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var q = db.CreateCommand();
        q.CommandText = "CREATE TABLE Blobs (Id int PRIMARY KEY, Payload image, Marker int)";
        q.ExecuteNonQuery();
        using var tx = db.BeginTransaction();
        q.Transaction = tx;
        q.CommandText = "INSERT INTO Blobs VALUES (@i, @p, 0)";
        var payload = new byte[1024 * 1024];
        new Random(358).NextBytes(payload);
        var id = q.Parameters.AddWithValue("@i", 0);
        var value = q.Parameters.AddWithValue("@p", payload);
        long baseline = GC.GetTotalMemory(true);
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        var timer = Stopwatch.StartNew();
        for (int i = 0; i < count; i++)
        {
            id.Value = i;
            payload[0] = (byte)i;
            value.Value = payload;
            if (q.ExecuteNonQuery() != 1) throw new Exception("Batch insert failed.");
            if (i == count / 2)
            {
                try { q.ExecuteNonQuery(); throw new Exception("Duplicate accepted."); }
                catch (SqlCeException e) when (e.NativeError == 25016) { }
            }
        }
        timer.Stop();
        long bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        long retained = GC.GetTotalMemory(true) - baseline;
        Console.WriteLine($"Batch encrypted={encrypted}, retained={retained}, allocated={bytes}, insert={timer.ElapsedMilliseconds} ms.");
        if (retained > 8 * 1024 * 1024) throw new Exception("Batch retained too many payload pages.");
        using (var read = new SqlCeCommand("SELECT Payload FROM Blobs WHERE Id=2", db, tx))
        {
            payload[0] = 2;
            if (!payload.AsSpan().SequenceEqual((byte[])read.ExecuteScalar()!))
                throw new Exception("Pending value changed after eviction.");
        }
        tx.Commit(CommitMode.Immediate);
        db.Close();
        db.Open();
        q.Transaction = null;
        q.Parameters.Clear();
        // Reallocating the payloads would exhaust this 26 MiB database.
        long length = new FileInfo(path).Length;
        long before = GC.GetAllocatedBytesForCurrentThread();
        q.CommandText = "UPDATE Blobs SET Marker=Id+1";
        if (q.ExecuteNonQuery() != count) throw new Exception("Missing marker update.");
        long update = GC.GetAllocatedBytesForCurrentThread() - before;
        Console.WriteLine($"Batch encrypted={encrypted}, marker update allocated={update}.");
        if (update >= 16 * 1024 * 1024) throw new Exception("Marker update read unrelated values.");
        using (var rollback = db.BeginTransaction())
        {
            q.Transaction = rollback;
            q.CommandText = "UPDATE Blobs SET Marker=DATALENGTH(Payload), Payload=NULL WHERE Id=2";
            if (q.ExecuteNonQuery() != 1) throw new Exception("Missing payload replacement.");
            q.CommandText = "SELECT Marker FROM Blobs WHERE Id=2 AND Payload IS NULL";
            if ((int)q.ExecuteScalar()! != payload.Length) throw new Exception("Wrong payload expression.");
            rollback.Rollback();
        }
        q.Transaction = null;
        q.CommandText = "UPDATE Blobs SET Marker=42 WHERE Id=2 AND Payload IS NOT NULL";
        if (q.ExecuteNonQuery() != 1) throw new Exception("Payload predicate missed a row.");
        q.CommandText = "SELECT Id, Payload, Marker FROM Blobs WHERE Id=3";
        using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
        {
            if (!cursor.Read()) throw new Exception("Missing updatable row.");
            cursor.SetInt32(2, 43);
            cursor.Update();
        }
        db.Close();
        if (new FileInfo(path).Length != length) throw new Exception("Marker update grew the file.");
        db.Open();
        q.CommandText = "SELECT Id, Payload, Marker FROM Blobs";
        using var reader = q.ExecuteReader();
        var seen = new HashSet<int>();
        while (reader.Read())
        {
            int key = reader.GetInt32(0);
            if (reader.GetInt32(2) != (key is 2 or 3 ? key + 40 : key + 1)) throw new Exception("Incorrect marker.");
            payload[0] = (byte)key;
            if (!seen.Add(key) || key < 0 || key >= count || !payload.AsSpan().SequenceEqual((byte[])reader.GetValue(1)))
                throw new Exception("Batch payload changed.");
        }
        if (seen.Count != count) throw new Exception("Missing batch payload.");
    }
}
