using System;
using System.Data.SqlServerCe;
using System.IO;
using System.Threading;

public static class FlushIntervalTests
{
    static bool Windows { get { return Path.DirectorySeparatorChar == '\\'; } }

    static long Fingerprint(string path)
    {
        using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var hash = System.Security.Cryptography.SHA256.Create())
            return BitConverter.ToInt64(hash.ComputeHash(stream), 0);
    }

    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    public static void Run(string source)
    {
        var builder = new SqlCeConnectionStringBuilder();
        Check(builder.FlushInterval == 10, "Default flush interval.");
        foreach (int i in new int[] { -1, 0, 1001 })
        {
            try { builder.FlushInterval = i; throw new Exception("Invalid interval accepted."); }
            catch (ArgumentException) { }
        }
        builder.FlushInterval = 1000;
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(source, path);
        try
        {
            string cs = "Data Source=" + path;
            CheckVisibility(path, cs);
            File.Copy(source, path, true);
            CheckVisibility(path, cs + ";Flush Interval=60");
        }
        finally { File.Delete(path); }
    }

    static void CheckVisibility(string path, string cs)
    {
        long initial = Fingerprint(path);
        using (var db = new SqlCeConnection(cs))
        using (var peer = new SqlCeConnection(cs))
        using (var read = new SqlCeCommand("SELECT Qty FROM Items WHERE Id=42", peer))
        using (var change = new SqlCeCommand("UPDATE Items SET Qty=Qty+1 WHERE Id=42", db))
        {
            db.Open();
            peer.Open();
            change.ExecuteNonQuery();
            Check(Convert.ToInt32(read.ExecuteScalar()) == 14, "Peer missed autocommit.");
            using (var tx = db.BeginTransaction())
            {
                change.Transaction = tx;
                change.ExecuteNonQuery();
                tx.Commit(CommitMode.Deferred);
            }
            Check(Convert.ToInt32(read.ExecuteScalar()) == 15, "Peer missed deferred commit.");
            using (var tx = db.BeginTransaction())
            {
                change.Transaction = tx;
                change.ExecuteNonQuery();
                tx.Rollback();
            }
            Check(Convert.ToInt32(read.ExecuteScalar()) == 15, "Rollback changed committed image.");
            using (var tx = db.BeginTransaction()) tx.Commit(CommitMode.Immediate);
            if (Windows) Check(Fingerprint(path) == initial, "Empty transaction forced a write.");
            using (var tx = db.BeginTransaction())
            {
                change.Transaction = tx;
                change.ExecuteNonQuery();
                tx.Commit(CommitMode.Immediate);
            }
            Check(Convert.ToInt32(read.ExecuteScalar()) == 16, "Immediate commit lost changes.");
            long current = Windows ? Fingerprint(path) : 0;
            if (Windows) Check(current != initial, "Immediate commit was deferred.");
            change.Transaction = null;
            change.ExecuteNonQuery();
            db.Close();
            Check(Convert.ToInt32(read.ExecuteScalar()) == 17, "Writer close lost changes.");
            if (Windows) Check(Fingerprint(path) == current, "Nonfinal close forced a write.");
            peer.Close();
            Check(Fingerprint(path) != current, "Last close did not flush.");
        }
        if (cs.IndexOf("Flush Interval", StringComparison.Ordinal) < 0) return;
        long saved = Fingerprint(path);
        using (var first = new SqlCeConnection("Data Source=" + path + ";Flush Interval=1"))
        using (var db = new SqlCeConnection(cs))
        using (var command = db.CreateCommand())
        {
            first.Open();
            db.Open();
            command.CommandText = "SELECT Qty FROM Items WHERE Id=42";
            Check(Convert.ToInt32(command.ExecuteScalar()) == 17, "Reopen lost pending changes.");
            command.CommandText = "UPDATE Items SET Qty=18 WHERE Id=42";
            command.ExecuteNonQuery();
            first.Close();
            if (Windows) Check(SpinWait.SpinUntil(() => Fingerprint(path) != saved, 15000),
                "Second connection replaced the first connection's flush interval.");
        }
    }
}
