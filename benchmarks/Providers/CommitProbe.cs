using System;
using System.Data;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;

public static partial class Program
{
    // Reopen after the last handle closes, then attach to the open file.
    // OS caches remain warm. Keep correctness checks outside both timers.
    static void MeasureOpens(string directory, string input, bool exclusive)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Guid.NewGuid() + (Ce ? ".sdf" : ".db"));
        File.Copy(input, path);
        try
        {
            Console.WriteLine("Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes");
            allocations = true;
            for (run = 0; run <= 20; run++)
            using (var first = Connect(path))
            using (var peer = exclusive ? null : Connect(path))
            {
                Measure("Open", first.Open);
                if (peer != null) Measure("OpenPeer", peer.Open);
                string sql = "SELECT Payload FROM Entries WHERE Id = " + (rows - 1);
                using (var q = Query(first, sql)) Check((string)q.ExecuteScalar() == Value(rows - 1));
                if (peer != null)
                    using (var q = Query(peer, sql)) Check((string)q.ExecuteScalar() == Value(rows - 1));
            }
        }
        finally { File.Delete(path); }
    }

    static void MeasureCommits(string directory, string input = null)
    {
        Directory.CreateDirectory(directory);
        string seed = Path.Combine(directory, Guid.NewGuid() + (Ce ? ".sdf" : ".db"));
        string path = seed + ".copy" + Path.GetExtension(seed);
        try
        {
            if (input == null) Run(seed, seedOnly: true);
            else File.Copy(input, seed);
            Console.WriteLine("Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes");
            allocations = true;
            for (run = 0; run <= 9; run++)
            {
                File.Copy(seed, path, true);
                using (var db = Connect(path))
                {
                    Measure("Open", db.Open);
                    MeasureCommit(db, "Update", "UPDATE Entries SET Payload = 'changed' WHERE Id = 7");
                    MeasureCommit(db, "Delete", "DELETE FROM Entries WHERE Id = 8");
                }
                using (var db = Connect(path))
                {
                    db.Open();
                    using (var q = Query(db, "SELECT Payload FROM Entries WHERE Id = 7"))
                        Check((string)q.ExecuteScalar() == "changed");
                    using (var q = Query(db, "SELECT Payload FROM Entries WHERE Id = 8"))
                        Check(q.ExecuteScalar() == null);
                    using (var q = Query(db, "SELECT COUNT(*) FROM Entries"))
                        Check(Convert.ToInt32(q.ExecuteScalar()) == rows - 1);
                }
            }
        }
        finally
        {
            File.Delete(path);
            File.Delete(seed);
        }
    }

    // Isolate point writes from the cost of flushing a fresh database copy.
    // Include final close so deferred and immediate commits both reach disk.
    static void MeasurePointClose(string directory, string input, bool batch)
    {
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Guid.NewGuid() + ".sdf");
        Console.WriteLine("Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes");
        allocations = true;
        for (run = 0; run <= 9; run++)
        for (int step = 0; step < (batch ? 2 : 5); step++)
        {
            int variant = batch ? (run + step) % 2 * 2 + 1 : (run + step) % 5;
            bool last = variant == 4;
            bool delete = variant >= 2, immediate = last || variant % 2 == 1;
            string name = (delete ? "Delete" : "Update") + (immediate ? "Immediate" : "Auto") + "Close";
            if (last) name += "Last";
            if (batch) name += "10";
            var ids = new int[batch ? 10 : 1];
            var statements = new string[ids.Length];
            for (int i = 0; i < ids.Length; i++)
            {
                ids[i] = batch ? 1 + i * (rows / 10) : last ? rows - 1 : 7;
                statements[i] = (delete ? "DELETE FROM Entries WHERE Id = " : "UPDATE Entries SET Payload = 'changed' WHERE Id = ") + ids[i];
            }
            File.Copy(input, path);
            try
            {
                using (var copy = File.OpenWrite(path)) copy.Flush(true);
                using (var db = Connect(path))
                {
                    db.Open();
                    Measure(name, () =>
                    {
                        using (var tx = immediate ? db.BeginTransaction() : null)
                        {
                            foreach (string sql in statements)
                                using (var q = Query(db, sql, tx)) Check(q.ExecuteNonQuery() == 1);
                            if (tx != null) Commit(tx);
                        }
                        db.Close();
                    });
                }
                using (var db = Connect(path))
                {
                    db.Open();
                    foreach (int id in ids)
                        using (var q = Query(db, "SELECT Payload FROM Entries WHERE Id = " + id))
                            Check((string)q.ExecuteScalar() == (delete ? null : "changed"));
                    using (var q = Query(db, "SELECT COUNT(*) FROM Entries"))
                        Check(Convert.ToInt32(q.ExecuteScalar()) == rows - (delete ? ids.Length : 0));
                }
            }
            finally { File.Delete(path); }
        }
    }

    // Append to an existing indexed table. Include final close so the
    // comparison covers publication even with deferred autocommit.
    static void MeasureAppendClose(string directory, string input, bool transaction)
    {
        const int count = 16;
        Directory.CreateDirectory(directory);
        string path = Path.Combine(directory, Guid.NewGuid() + ".sdf");
        Console.WriteLine("Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes");
        allocations = true;
        for (run = 0; run <= 9; run++)
        {
            File.Copy(input, path);
            try
            {
                using (var copy = File.OpenWrite(path)) copy.Flush(true);
                using (var db = Connect(path))
                {
                    db.Open();
                    Measure(transaction ? "AppendTxClose16" : "AppendAutoClose16", delegate {
                        using (var tx = transaction ? db.BeginTransaction() : null)
                        {
                            using (var q = Query(db, "INSERT INTO Entries (Id, Payload) VALUES (@id, @value)", tx))
                            {
                                var id = Parameter(q, "@id", DbType.Int32);
                                var value = Parameter(q, "@value", DbType.String);
                                for (int i = rows; i < rows + count; i++)
                                {
                                    id.Value = i;
                                    value.Value = Value(i);
                                    Check(q.ExecuteNonQuery() == 1);
                                }
                            }
                            if (tx != null) Commit(tx);
                        }
                        db.Close();
                    });
                }
                using (var db = Connect(path))
                {
                    db.Open();
                    Read(db, rows, count, true);
                    using (var q = Query(db, "SELECT COUNT(*) FROM Entries"))
                        Check(Convert.ToInt32(q.ExecuteScalar()) == rows + count);
                }
            }
            finally { File.Delete(path); }
        }
    }

    static void MeasureCommit(DbConnection db, string name, string sql)
    {
        long before = GC.GetAllocatedBytesForCurrentThread();
        long start = Stopwatch.GetTimestamp();
        using (var tx = db.BeginTransaction())
        {
            using (var q = Query(db, sql, tx)) Check(q.ExecuteNonQuery() == 1);
            Commit(tx);
        }
        double elapsed = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
        long bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        if (run > 0) Console.WriteLine("{0},{1},{2},{3},{4},{5}", provider, rows, run, name,
            elapsed.ToString("F4", CultureInfo.InvariantCulture), bytes);
    }
}
