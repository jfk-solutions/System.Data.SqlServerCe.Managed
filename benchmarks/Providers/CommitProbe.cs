using System;
using System.Data.Common;
using System.Diagnostics;
using System.Globalization;
using System.IO;

public static partial class Program
{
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
