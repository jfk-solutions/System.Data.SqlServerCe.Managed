using System.Data.SqlServerCe;
using System.Diagnostics;

internal static class AppendRowTests
{
    static byte[] ReadImage(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] image = new byte[stream.Length];
        stream.ReadExactly(image);
        return image;
    }

    internal static void Run()
    {
        // Both files must be durable after each insert to compare physical bytes.
        const string synchronous = "System.Data.SqlServerCe.Managed.SynchronousWrites";
        AppContext.TryGetSwitch(synchronous, out bool previous);
        try
        {
            AppContext.SetSwitch(synchronous, false);
            foreach (bool encrypted in new[] { false, true })
            {
                DeferredAppend(encrypted, false);
                DeferredAppend(encrypted, true);
            }
            AppContext.SetSwitch(synchronous, true);
            Compare();
        }
        finally { AppContext.SetSwitch(synchronous, previous); }
    }

    static void DeferredAppend(bool encrypted, bool bitmap)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Autoshrink Threshold=0" + (encrypted ? ";Password=Append123" : "");
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using var db = new SqlCeConnection(cs);
            db.Open();
            using var q = db.CreateCommand();
            q.CommandText = "CREATE TABLE Entries (Id int CONSTRAINT PKEntries PRIMARY KEY, Payload varbinary(2200))";
            q.ExecuteNonQuery();
            // The wide fixture needs a new page for each row and starts
            // beyond the inline directory. The narrow rows fit on one page.
            int initial = bitmap ? 35 : 1;
            var payload = new byte[bitmap ? 2200 : 4];
            using (var tx = db.BeginTransaction())
            {
                using var seed = new SqlCeCommand("INSERT INTO Entries VALUES (@id, @data)", db, tx);
                var id = seed.Parameters.AddWithValue("@id", 0);
                seed.Parameters.AddWithValue("@data", payload);
                for (int i = 0; i < initial; i++)
                {
                    id.Value = i;
                    seed.ExecuteNonQuery();
                }
                tx.Commit();
            }
            db.Close();
            // Unallocated extents should cost nothing on a point insert.
            const int length = 2 * 1024 * 1024;
            using (var file = File.OpenWrite(path)) file.SetLength(length);
            db.Open();
            using var peer = new SqlCeConnection(cs);
            peer.Open();
            using var count = new SqlCeCommand("SELECT COUNT(*) FROM Entries", peer);
            q.CommandText = "SELECT * FROM Entries";
            using (var direct = new SqlCeCommand("Entries", db)
                { CommandType = System.Data.CommandType.TableDirect, IndexName = "PKEntries" })
            using (var snapshot = direct.ExecuteReader())
            using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                // Keep a second reader on the first relocated pages while
                // subsequent writes recycle their physical addresses.
                long Insert(int i)
                {
                    var row = cursor.CreateRecord();
                    row.SetInt32(0, i);
                    row.SetValue(1, payload);
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    cursor.Insert(row);
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    if ((int)count.ExecuteScalar()! != i + 1) throw new Exception("Stale peer after point insert.");
                    return allocated;
                }
                Insert(initial);
                using var first = direct.ExecuteReader();
                long totalBytes = 0;
                for (int i = initial + 1; i < initial + 16; i++)
                {
                    long allocated = Insert(i);
                    if (allocated >= length)
                        throw new Exception($"Point insert allocated {allocated} bytes for a {length}-byte file.");
                    totalBytes += allocated;
                }
                if (!first.Seek(DbSeekOptions.FirstEqual, initial) || !first.Read() ||
                    first.GetInt32(0) != initial || first.Read() || first.Seek(DbSeekOptions.FirstEqual, initial + 1))
                    throw new Exception("A later insert changed a relocated snapshot.");
                if (totalBytes / 15 >= (bitmap ? 180000 : encrypted ? 110000 : 80000))
                    throw new Exception($"Point append allocated {totalBytes / 15} bytes per insert.");
                if (snapshot.Seek(DbSeekOptions.FirstEqual, initial))
                    throw new Exception("Older index reader picked up a later insert.");
                if (!snapshot.Seek(DbSeekOptions.FirstEqual, initial - 1) || !snapshot.Read() ||
                    snapshot.GetInt32(0) != initial - 1)
                    throw new Exception("Older reader lost its original page.");
                using var fresh = direct.ExecuteReader();
                if (!fresh.Seek(DbSeekOptions.FirstEqual, initial + 15) || !fresh.Read() ||
                    fresh.GetInt32(0) != initial + 15)
                    throw new Exception("New reader missed the last relocated page.");
            }
            if (encrypted)
            {
                using var wrong = new SqlCeConnection("Data Source=" + path + ";Password=Invalid");
                try { wrong.Open(); throw new Exception("Cached snapshot bypassed password validation."); }
                catch (SqlCeException e) when (e.NativeError == 25028) { }
            }
            peer.Close();
            db.Close();
            using (var engine = new SqlCeEngine(cs))
                if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid directory after append.");
            peer.Open();
            count.CommandText = "SELECT Id FROM Entries ORDER BY Id";
            using var reader = count.ExecuteReader();
            for (int i = 0; i < initial + 16; i++)
                if (!reader.Read() || reader.GetInt32(0) != i) throw new Exception("Missing durable insert.");
            if (reader.Read()) throw new Exception("Unexpected durable insert.");
        }
        finally { File.Delete(path); }
    }

    static void Compare()
    {
        foreach (bool encrypted in new[] { false, true })
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
            string reference = path + ".copy.sdf";
            string Connection(string file) => "Data Source=" + file + (encrypted ? ";Password=Append123" : "");
            try
            {
                using (var engine = new SqlCeEngine(Connection(path))) engine.CreateDatabase();
                using (var seed = new SqlCeConnection(Connection(path)))
                using (var q = seed.CreateCommand())
                {
                    seed.Open();
                    q.CommandText = "CREATE TABLE Entries (Id int IDENTITY PRIMARY KEY, Code int NOT NULL, Label nvarchar(80))";
                    q.ExecuteNonQuery();
                    q.CommandText = "CREATE UNIQUE INDEX IX ON Entries(Code DESC)";
                    q.ExecuteNonQuery();
                    using var tx = seed.BeginTransaction();
                    q.Transaction = tx;
                    q.CommandText = "INSERT INTO Entries (Code, Label) VALUES (@code, @text)";
                    var code = q.Parameters.AddWithValue("@code", 0);
                    q.Parameters.AddWithValue("@text", new string('x', 64));
                    for (int i = 1; i <= 2000; i++)
                    {
                        code.Value = -i;
                        q.ExecuteNonQuery();
                    }
                    tx.Commit();
                }
                File.Copy(path, reference);
                using var db = new SqlCeConnection(Connection(path));
                db.Open();
                using var query = new SqlCeCommand("SELECT Id,Code,Label FROM Entries WHERE Id<0", db);
                using var cursor = query.ExecuteResultSet(ResultSetOptions.Updatable);
                long fast = 0, full = 0, fastTicks = 0, fullTicks = 0;
                for (int i = 1; i <= 12; i++)
                {
                    // Compare autocommit against a reopened, fully decoded transaction.
                    using var other = new SqlCeConnection(Connection(reference));
                    other.Open();
                    using var tx = other.BeginTransaction();
                    using var baselineQuery = new SqlCeCommand(query.CommandText, other, tx);
                    using var baseline = baselineQuery.ExecuteResultSet(ResultSetOptions.Updatable);
                    int id = i == 10 ? 1 : -2000 - i;
                    string label = new('x', 64);
                    var control = baseline.CreateRecord();
                    control.SetInt32(1, id);
                    control.SetString(2, label);
                    var record = cursor.CreateRecord();
                    record.SetInt32(1, id);
                    record.SetString(2, label);
                    long before = GC.GetAllocatedBytesForCurrentThread();
                    long start = Stopwatch.GetTimestamp();
                    cursor.Insert(record);
                    long elapsed = Stopwatch.GetTimestamp() - start;
                    long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (i > 1) { fast += allocated; fastTicks += elapsed; }
                    before = GC.GetAllocatedBytesForCurrentThread();
                    start = Stopwatch.GetTimestamp();
                    baseline.Insert(control);
                    baseline.Close();
                    tx.Commit();
                    elapsed = Stopwatch.GetTimestamp() - start;
                    allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                    if (i > 1) { full += allocated; fullTicks += elapsed; }
                    if (OperatingSystem.IsWindows() && !ReadImage(path).AsSpan().SequenceEqual(ReadImage(reference)))
                        throw new Exception($"Append differs from transaction at row {i}.");
                }
                Console.WriteLine($"Append encrypted={encrypted}: {fast} vs {full} allocated bytes, " +
                    $"{fastTicks * 1000.0 / Stopwatch.Frequency:F1} vs {fullTicks * 1000.0 / Stopwatch.Frequency:F1} ms.");
                if (fast >= full) throw new Exception("No reduction in append allocations.");
                cursor.Close();
                db.Close();
                if (!ReadImage(path).AsSpan().SequenceEqual(ReadImage(reference)))
                    throw new Exception("Committed images differ.");
                db.Open();
                using var insert = new SqlCeCommand("INSERT INTO Entries(Code) VALUES (@code)", db);
                var value = insert.Parameters.AddWithValue("@code", -3000);
                insert.ExecuteNonQuery();
                value.Value = -3001;
                insert.ExecuteNonQuery();
                using var duplicate = new SqlCeCommand("INSERT INTO Entries(Code) VALUES (-2005)", db);
                try { duplicate.ExecuteNonQuery(); throw new Exception("Duplicate accepted."); }
                catch (SqlCeException e) when (e.NativeError == 25016) { }
                using var peer = new SqlCeConnection(Connection(path));
                peer.Open();
                using var count = new SqlCeCommand("SELECT COUNT(*) FROM Entries", peer);
                if ((int)count.ExecuteScalar()! != 2014) throw new Exception("Unexpected row count.");
                value.Value = -3002;
                insert.ExecuteNonQuery();
                using var change = new SqlCeCommand("DELETE FROM Entries WHERE Code=-3000", peer);
                if (change.ExecuteNonQuery() != 1) throw new Exception("Peer missed an insert.");
                value.Value = -3003;
                insert.ExecuteNonQuery();
                if ((int)count.ExecuteScalar()! != 2015) throw new Exception("Missed intervening write.");
                count.CommandText = "SELECT Id FROM Entries WHERE Code=-3003";
                if ((int)count.ExecuteScalar()! != 2017) throw new Exception("Incorrect identity after duplicate.");
            }
            finally { File.Delete(path); File.Delete(reference); }
        }
    }
}
