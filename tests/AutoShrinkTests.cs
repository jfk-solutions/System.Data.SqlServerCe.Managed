using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

public static class AutoShrinkTests
{
    static string Connect(string path, bool encrypted)
    {
        return "Data Source=" + path + ";Flush Interval=600" +
            (encrypted ? ";Max Buffer Size=256;Password=ShrinkTest38;Encryption Mode=Engine Default" : "");
    }

    static void Check(bool success, string message)
    {
        if (!success) throw new Exception("Auto shrink: " + message);
    }

    public static void Create(string path, int rows, bool encrypted)
    {
        string cs = Connect(path, encrypted);
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "CREATE TABLE Items (Id int PRIMARY KEY, V image)";
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO Items VALUES (@i,@v)";
            var id = q.Parameters.AddWithValue("@i", 0);
            var value = q.Parameters.Add("@v", SqlDbType.Image);
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                for (int i = 0; i < rows; i++)
                {
                    var bytes = new byte[1024 * 1024];
                    for (int j = 0; j < bytes.Length; j++) bytes[j] = (byte)(i + j);
                    id.Value = i;
                    value.Value = bytes;
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
        }
    }

    public static void Verify(string path, int rows, bool encrypted)
    {
        string cs = Connect(path, encrypted);
        using (var engine = new SqlCeEngine(cs)) Check(engine.Verify(VerifyOption.Enhanced), "verification");
        using (var db = new SqlCeConnection(cs))
        using (var q = new SqlCeCommand("SELECT Id,V FROM Items", db))
        {
            db.Open();
            using (var r = q.ExecuteReader())
            {
                Check(r.Read() && r.GetInt32(0) == rows - 1, "surviving key");
                var bytes = (byte[])r[1];
                Check(bytes.Length == 1024 * 1024, "payload length");
                for (int i = 0; i < bytes.Length; i++)
                    if (bytes[i] != (byte)(rows - 1 + i)) throw new Exception("Relocated image changed.");
                Check(!r.Read(), "unexpected row");
            }
        }
    }

    static void Delete(string path, int rows, bool encrypted, int threshold, bool shrink, CommitMode mode)
    {
        string cs = Connect(path, encrypted);
        long before = new FileInfo(path).Length;
        using (var first = new SqlCeConnection(cs + (threshold < 0 ? "" : ";Autoshrink Threshold=" + threshold)))
        using (var db = new SqlCeConnection(cs + ";Autoshrink Threshold=" + (shrink ? 0 : 1)))
        using (var q = db.CreateCommand())
        {
            first.Open();
            db.Open();
            q.CommandText = "DELETE FROM Items WHERE Id<" + (rows - 1);
            foreach (bool rollback in new[] { true, false })
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                Check(q.ExecuteNonQuery() == rows - 1, "deleted count");
                if (rollback) tx.Rollback();
                else tx.Commit(mode);
                if (rollback || mode == CommitMode.Deferred)
                    Check(new FileInfo(path).Length == before, "early file change");
                else Check((new FileInfo(path).Length < before) == shrink, "immediate threshold " + threshold);
            }
            using (var check = new SqlCeCommand("SELECT COUNT(*) FROM Items", first))
                Check(Equals(check.ExecuteScalar(), 1), "second connection");
        }
        long after = new FileInfo(path).Length;
        Check(shrink ? after < before && after % 65536 == 0 : after == before, "close threshold " + threshold);
        Verify(path, rows, encrypted);
    }

    public static void Boundaries(string original)
    {
        foreach (int threshold in new[] { 0, 47, 48, 100 })
        {
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
            File.Copy(original, path);
            try
            {
                Delete(path, 2, false, threshold, threshold == 47, CommitMode.Immediate);
            }
            finally { File.Delete(path); }
        }
    }

#if NET
    static void CheckRetry(string path)
    {
        Create(path, 4, true);
        string cs = Connect(path, true) + ";File Access Retry Timeout=1";
        long before = new FileInfo(path).Length;
        using (var reader = new SqlCeConnection(cs))
        using (var writer = new SqlCeConnection(cs))
        using (var scan = new SqlCeCommand("SELECT Id,V FROM Items", reader))
        {
            reader.Open();
            writer.Open();
            using var cursor = scan.ExecuteReader();
            Check(cursor.Read(), "first snapshot row");
            using var tx = writer.BeginTransaction();
            using var edit = new SqlCeCommand("DELETE FROM Items WHERE Id<3", writer, tx);
            Check(edit.ExecuteNonQuery() == 3, "retry delete");
            if (OperatingSystem.IsWindows())
            {
                using var block = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
                try { tx.Commit(CommitMode.Immediate); throw new Exception("Blocked shrink succeeded."); }
                catch (UnauthorizedAccessException) { }
                catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33) { }
                Check(new FileInfo(path).Length == before, "failed shrink changed file");
            }
            tx.Commit(CommitMode.Immediate);
            Check(new FileInfo(path).Length < before, "retry failed to trim tail");
            int count = 0;
            do
            {
                var bytes = (byte[])cursor[1];
                Check(bytes.Length == 1024 * 1024 && bytes[0] == cursor.GetInt32(0), "old generation");
                count++;
            } while (cursor.Read());
            Check(count == 4, "incomplete old snapshot");
        }
        Verify(path, 4, true);
    }
#endif

    public static void Run(string output)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        try
        {
#if NET
            CheckRetry(path);
            File.Delete(path);
#endif
            Create(path, 4, false);
            Delete(path, 4, false, -1, true, CommitMode.Deferred);
            File.Delete(path);
            Create(path, 2, false);
            Delete(path, 2, false, 60, false, CommitMode.Immediate);
            File.Delete(path);
            Create(output, 7, true);
            Delete(output, 7, true, 60, true, CommitMode.Immediate);
        }
        finally { File.Delete(path); }
    }
}
