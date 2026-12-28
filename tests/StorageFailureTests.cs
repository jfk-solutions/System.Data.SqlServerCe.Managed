using System.Data.SqlServerCe;
using System.Reflection;
using System.Runtime.CompilerServices;

static class StorageFailureTests
{
    const BindingFlags Flags = BindingFlags.Instance | BindingFlags.NonPublic;
    const int Extent = 65536;
    const int DiskFull = unchecked((int)0x80070070);

    // Impose a quota on one temporary stream, never on the host filesystem.
    sealed class LimitedFile(string path) : FileStream(path, FileMode.CreateNew, FileAccess.ReadWrite,
        FileShare.None, 1, FileOptions.DeleteOnClose)
    {
        internal long Limit = long.MaxValue;
        internal int WritesBeforeFailure = -1;
        internal int ReadsBeforeFailure = -1;

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (Position + buffer.Length > Limit || WritesBeforeFailure == 0)
            {
                if (Position + 53 <= Limit && buffer.Length >= 53) base.Write(buffer[..53]);
                throw new IOException("Simulated full temporary storage.", DiskFull);
            }
            if (WritesBeforeFailure > 0) WritesBeforeFailure--;
            base.Write(buffer);
        }

        public override int Read(Span<byte> buffer)
        {
            if (ReadsBeforeFailure == 0) throw new IOException("Interrupted spill read.");
            if (ReadsBeforeFailure > 0) ReadsBeforeFailure--;
            return base.Read(buffer);
        }
    }

    static object Field(object obj, string name) => obj.GetType().GetField(name, Flags)!.GetValue(obj)!;
    static object Install(SqlCeConnection db, LimitedFile file)
    {
        var cache = Field(Field(Field(db, "file"), "Shared"), "Cache");
        var storage = cache.GetType().GetField("storage", Flags)!;
        if (storage.GetValue(cache) != null) throw new Exception("Test requires a small starting file.");
        storage.SetValue(cache, file);
        return cache;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static void AddBlock(object cache, byte value)
    {
        byte[] bytes = new byte[Extent];
        bytes[0] = value;
        try { cache.GetType().GetMethod("Add", Flags)!.Invoke(cache, [bytes, false]); }
        catch (TargetInvocationException e) when (e.InnerException is IOException error) { throw error; }
    }

    static void ReuseSlot(string cs, string temp)
    {
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var file = new LimitedFile(temp) { Limit = Extent };
        var cache = Install(db, file);
        AddBlock(cache, 1);
        GC.Collect();
        file.WritesBeforeFailure = 0;
        try { AddBlock(cache, 2); throw new Exception("Expected partial write."); }
        catch (IOException e) when (e.HResult == DiskFull) { }
        if (file.Position != 53) throw new Exception("Test did not interrupt a reused slot.");
        file.WritesBeforeFailure = -1;
        AddBlock(cache, 3);
        file.Position = 0;
        if (file.ReadByte() != 3 || file.Length != Extent) throw new Exception("Lost reusable spill slot.");
    }

    static void RollbackFailedSpill(string cs, string temp)
    {
        using var db = new SqlCeConnection(cs);
        db.Open();
        using var file = new LimitedFile(temp) { WritesBeforeFailure = 2 };
        Install(db, file);
        using var cmd = new SqlCeCommand("INSERT INTO Samples VALUES (1,@payload)", db);
        byte[] data = new byte[1100000];
        new Random(73).NextBytes(data);
        cmd.Parameters.AddWithValue("@payload", data);
        using (var tx = db.BeginTransaction())
        {
            cmd.Transaction = tx;
            try
            {
                cmd.ExecuteNonQuery();
                tx.Commit(CommitMode.Immediate);
                throw new Exception("Expected spill failure.");
            }
            catch (IOException e) when (e.HResult == DiskFull) { }
            file.WritesBeforeFailure = -1;
            tx.Rollback();
        }
        using (var count = new SqlCeCommand("SELECT COUNT(*) FROM Samples", db))
            if (count.ExecuteScalar() is not 0) throw new Exception("Incomplete payload became visible.");
        using (var tx = db.BeginTransaction())
        {
            cmd.Transaction = tx;
            cmd.ExecuteNonQuery();
            tx.Commit(CommitMode.Immediate);
        }
        db.Close();
        using var engine = new SqlCeEngine(cs);
        if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid retry image.");
        db.Open();
        using var check = new SqlCeCommand("SELECT Payload FROM Samples", db);
        if (check.ExecuteScalar() is not byte[] saved || !saved.SequenceEqual(data))
            throw new Exception("Payload mismatch after retry.");
    }

    static void RetryFinalClose(string cs, string path)
    {
        byte[] before = File.ReadAllBytes(path);
        using var db = new SqlCeConnection(cs + ";Flush Interval=1000");
        db.Open();
        using var file = new LimitedFile(path + ".tmp");
        Install(db, file);
        using var q = new SqlCeCommand("INSERT INTO Samples VALUES (7,@value)", db);
        byte[] payload = new byte[1100000];
        new Random(17).NextBytes(payload);
        q.Parameters.AddWithValue("@value", payload);
        q.ExecuteNonQuery();
        int failures = 0;
        db.FlushFailure += (sender, args) =>
        {
            if (sender == db && args.Message == "Interrupted spill read.") failures++;
            if (failures == 1) db.Close();
            throw new Exception("Handler errors must not replace the original I/O error.");
        };
        file.ReadsBeforeFailure = 2;
        try { db.Close(); throw new Exception("Close ignored an interrupted spill read."); }
        catch (IOException e) when (e.Message == "Interrupted spill read.") { }
        finally { file.ReadsBeforeFailure = -1; }
        if (db.State != System.Data.ConnectionState.Open) throw new Exception("Failed close lost the session.");
        var handle = (FileStream)Field(Field(Field(db, "file"), "Shared"), "Stream");
        byte[] disk = new byte[handle.Length];
        handle.Position = 0;
        handle.ReadExactly(disk);
        if (!disk.SequenceEqual(before)) throw new Exception("Failed close replaced the original file.");
        if (Directory.EnumerateFiles(Path.GetDirectoryName(path)!, Path.GetFileName(path) + ".*.tmp").Any())
            throw new Exception("Incomplete staged image not removed.");
        db.Close();
        db.Open();
        using var check = new SqlCeCommand("SELECT Payload FROM Samples WHERE Id=7", db);
        if (check.ExecuteScalar() is not byte[] saved || !saved.SequenceEqual(payload))
            throw new Exception("Retry lost the deferred commit.");
        if (failures != 1) throw new Exception("Expected exactly one close failure notification.");
    }

    static void RetryCursorBatch(string cs, string path)
    {
        const string option = "System.Data.SqlServerCe.Managed.BatchResultSetInserts";
        AppContext.TryGetSwitch(option, out bool original);
        try
        {
            AppContext.SetSwitch(option, true);
            using var db = new SqlCeConnection(cs + ";File Access Retry Timeout=1");
            db.Open();
            using var query = new SqlCeCommand("SELECT Id, Payload FROM Samples", db);
            foreach (int id in new[] { 1, 2 })
            {
                using var cursor = query.ExecuteResultSet(ResultSetOptions.Updatable);
                var row = cursor.CreateRecord();
                row.SetValues(new object[] { id, new byte[] { (byte)id } });
                cursor.Insert(row);
                using (var block = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    try
                    {
                        if (id == 1) cursor.Close();
                        else db.Close();
                        throw new Exception("Batch published despite blocked replacement.");
                    }
                    catch (IOException e) when ((e.HResult & 65535) is 32 or 33) { }
                    catch (UnauthorizedAccessException) { }
                }
                if (db.State != System.Data.ConnectionState.Open) throw new Exception("Cannot retry batch close.");
                if (id == 1) cursor.Close();
                db.Close();
                db.Open();
                using var count = new SqlCeCommand("SELECT COUNT(*) FROM Samples", db);
                if (!Equals(count.ExecuteScalar(), id)) throw new Exception("Retry lost or duplicated a batch.");
            }
        }
        finally { AppContext.SetSwitch(option, original); }
    }

    static void RetryBatchedCapture(string cs, string path)
    {
        using (var data = File.OpenWrite(path))
        {
            data.SetLength(40 * Extent);
            for (int i = 1; i < 40; i++)
            {
                data.Position = i * Extent + 100;
                data.WriteByte((byte)i);
            }
        }
        using var reader = new SqlCeConnection(cs + ";Mode=Read Only;Temp File Directory=" + Path.GetTempPath());
        reader.Open();
        using var storage = new LimitedFile(path + ".tmp") { Limit = 6 * Extent };
        Install(reader, storage);
        using var writer = new SqlCeConnection(cs);
        try { writer.Open(); throw new Exception("Batch exceeded the temporary storage quota."); }
        catch (IOException e) when (e.HResult == DiskFull) { }
        if (storage.Position != 4 * Extent + 53)
            throw new Exception($"Expected a partial batch after four extents, got {storage.Position} bytes.");
        using var count = new SqlCeCommand("SELECT COUNT(*) FROM Samples", reader);
        if (!Equals(count.ExecuteScalar(), 0)) throw new Exception("Failed capture changed the reader.");
        storage.Limit = long.MaxValue;
        writer.Open();
        using var insert = new SqlCeCommand("INSERT INTO Samples VALUES (1, NULL)", writer);
        insert.ExecuteNonQuery();
        if (!Equals(count.ExecuteScalar(), 1)) throw new Exception("Capture retry did not publish.");
        writer.Close();
        reader.Close();
    }

    internal static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = $"Data Source={path};Max Buffer Size=256;Password=SpillTest";
        try
        {
            using var engine = new SqlCeEngine(cs);
            engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using var q = new SqlCeCommand("CREATE TABLE Samples (Id int PRIMARY KEY, Payload image)", db);
                q.ExecuteNonQuery();
            }
            ReuseSlot(cs, path + ".tmp");
            string copy = path + ".retry.sdf";
            File.Copy(path, copy);
            try { RetryBatchedCapture(cs.Replace(path, copy), copy); }
            finally { File.Delete(copy); }
            File.Copy(path, copy);
            try { RetryFinalClose(cs.Replace(path, copy), copy); }
            finally { File.Delete(copy); }
            if (OperatingSystem.IsWindows())
            {
                File.Copy(path, copy);
                try { ShadowCommitTests.WithReplacement(() => RetryCursorBatch(cs.Replace(path, copy), copy)); }
                finally { File.Delete(copy); }
            }
            RollbackFailedSpill(cs, path + ".tmp");
        }
        finally { File.Delete(path); }
    }
}
