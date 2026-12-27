using System;
using System.Data;
using System.Data.Common;
using System.Data.SqlServerCe;
using System.Diagnostics;
using System.Globalization;
using System.IO;

// The same source also compiles with the .NET Framework compiler for CE 4.
public static partial class Program
{
    static string provider;
    static int rows, run;
    static int? bufferKiB;
#if !NATIVE
    static bool shadow;
#endif
    static bool allocations, retained = false;
    static bool Ce { get { return provider == "Managed" || provider == "CE4"; } }
    static string Value(int i) { return "Item" + i.ToString("D6", CultureInfo.InvariantCulture); }
    static void Check(bool ok) { if (!ok) throw new InvalidDataException("Unexpected query result."); }

    static DbConnection Connect(string path)
    {
        if (Ce)
        {
            var options = new SqlCeConnectionStringBuilder { DataSource = path };
#if !NATIVE
            if (shadow) options.FileMode = "Exclusive";
#endif
            if (bufferKiB.HasValue) options.MaxBufferSize = bufferKiB.Value;
            return new SqlCeConnection(options.ConnectionString);
        }
#if !NATIVE
        if (provider == "Microsoft.Data.Sqlite")
            return new Microsoft.Data.Sqlite.SqliteConnection(new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder {
                DataSource = path, Pooling = false }.ConnectionString);
        if (provider == "System.Data.SQLite")
            return new System.Data.SQLite.SQLiteConnection(new System.Data.SQLite.SQLiteConnectionStringBuilder {
                DataSource = path, Pooling = false }.ConnectionString);
#endif
        throw new ArgumentException(provider);
    }

    static DbCommand Query(DbConnection db, string sql, DbTransaction tx = null)
    {
        var q = db.CreateCommand();
        q.CommandText = sql;
        q.Transaction = tx;
        return q;
    }

    static DbParameter Parameter(DbCommand q, string name, DbType type)
    {
        var p = q.CreateParameter();
        p.ParameterName = name;
        p.DbType = type;
        if (type == DbType.String) p.Size = 16;
        q.Parameters.Add(p);
        return p;
    }

    static void Measure(string name, Action action)
    {
        if (retained) { action(); return; }
        if (memory != null) { memory.Measure(name, action); return; }
        long before = allocations ? GC.GetAllocatedBytesForCurrentThread() : 0;
        var t = Stopwatch.StartNew();
        action();
        t.Stop();
        long bytes = allocations ? GC.GetAllocatedBytesForCurrentThread() - before : 0;
        if (allocations && run > 0)
        {
            Console.WriteLine("{0},{1},{2},{3},{4},{5}", provider, rows, run, name,
                t.Elapsed.TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture), bytes);
            return;
        }
        if (run > 0) Console.WriteLine("{0},{1},{2},{3},{4}", provider, rows, run, name,
            t.Elapsed.TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture));
    }

    static void Commit(DbTransaction tx)
    {
        if (Ce) ((SqlCeTransaction)tx).Commit(CommitMode.Immediate);
        else tx.Commit();
    }

    static void Insert(DbConnection db)
    {
        using (var tx = db.BeginTransaction())
        {
            long baseline = retained ? GC.GetTotalMemory(true) : 0;
            using (var q = Query(db, "INSERT INTO Entries (Id, Payload) VALUES (@id, @value)", tx))
            {
                var id = Parameter(q, "@id", DbType.Int32);
                var value = Parameter(q, "@value", DbType.String);
                q.Prepare();
                for (int i = 0; i < rows; ++i)
                {
                    id.Value = i;
                    value.Value = Value(i);
                    Check(q.ExecuteNonQuery() == 1);
                }
            }
            if (retained && run > 0)
                Console.WriteLine("{0},{1},{2},{3}", provider, rows, run, GC.GetTotalMemory(true) - baseline);
            Commit(tx);
        }
        db.Close();
    }

    static void Read(DbConnection db, int start, int count, bool range, string workload = null)
    {
        LabelRow[] result = null;
        int n = 0;
        Action load = delegate {
            result = new LabelRow[count];
            using (var q = Query(db, "SELECT Id, Payload FROM Entries" +
                (range ? " WHERE Id >= " + start + " AND Id < " + (start + count) : "")))
            using (var r = q.ExecuteReader())
                while (r.Read())
                    result[n++] = new LabelRow { Id = r.GetInt32(0), Text = r.GetString(1) };
        };
        if (workload == null) load();
        else Measure(workload, load);
        Check(n == count);
        var seen = new System.Collections.BitArray(count);
        foreach (var row in result)
        {
            int offset = row.Id - start;
            Check(offset >= 0 && offset < count && !seen[offset] && row.Text == Value(row.Id));
            seen[offset] = true;
        }
    }

    static void Lookup(DbConnection db)
    {
        string[] result = null;
        Measure("Lookup", delegate {
            result = new string[100];
            using (var q = Query(db, "SELECT Payload FROM Entries WHERE Id = @id"))
            {
                var p = Parameter(q, "@id", DbType.Int32);
                q.Prepare();
                for (int i = 0; i < result.Length; ++i)
                {
                    p.Value = (i * 7919) % rows;
                    result[i] = (string)q.ExecuteScalar();
                }
            }
        });
        for (int i = 0; i < result.Length; ++i) Check(result[i] == Value((i * 7919) % rows));
    }

    static void Run(string path, bool seedOnly = false)
    {
        if (Ce)
            using (var e = new SqlCeEngine(new SqlCeConnectionStringBuilder { DataSource = path }.ConnectionString))
                e.CreateDatabase();
        using (var db = Connect(path))
        {
            db.Open();
            if (!Ce)
            {
                using (var q = Query(db, "PRAGMA journal_mode=DELETE")) Check((string)q.ExecuteScalar() == "delete");
                using (var q = Query(db, "PRAGMA synchronous=FULL")) q.ExecuteNonQuery();
                using (var q = Query(db, "PRAGMA synchronous")) Check(Convert.ToInt32(q.ExecuteScalar()) == 2);
                using (var q = Query(db, "SELECT sqlite_version()"))
                    Console.Error.WriteLine("{0} SQLite {1}", provider, q.ExecuteScalar());
            }
            using (var q = Query(db, "CREATE TABLE Entries (Id " + (Ce ? "int" : "INTEGER") +
                " NOT NULL PRIMARY KEY, Payload nvarchar(16) NOT NULL)")) q.ExecuteNonQuery();
            Measure("Insert", delegate { Insert(db); });
            if (seedOnly) return;
            Measure("Open", db.Open);
            Read(db, 0, rows, false, "Scan");
            Read(db, rows / 2, 1000, true, "Range");
            Lookup(db);
            Measure("Max", delegate {
                using (var q = Query(db, "SELECT MAX(Id) FROM Entries"))
                    Check(Convert.ToInt32(q.ExecuteScalar()) == rows - 1);
            });
            Measure("Count", delegate {
                using (var q = Query(db, "SELECT COUNT(*) FROM Entries"))
                    Check(Convert.ToInt32(q.ExecuteScalar()) == rows);
            });
            Measure("Update", delegate {
                using (var tx = db.BeginTransaction())
                {
                    using (var q = Query(db, "UPDATE Entries SET Payload = 'changed' WHERE Id = 7", tx))
                        Check(q.ExecuteNonQuery() == 1);
                    Commit(tx);
                }
            });
            Measure("Delete", delegate {
                using (var tx = db.BeginTransaction())
                {
                    using (var q = Query(db, "DELETE FROM Entries WHERE Id = 8", tx))
                        Check(q.ExecuteNonQuery() == 1);
                    Commit(tx);
                }
            });
            db.Close();
            db.Open();
            using (var q = Query(db, "SELECT Payload FROM Entries WHERE Id = 7")) Check((string)q.ExecuteScalar() == "changed");
            using (var q = Query(db, "SELECT Payload FROM Entries WHERE Id = 8")) Check(q.ExecuteScalar() == null);
            using (var q = Query(db, "SELECT COUNT(*) FROM Entries")) Check(Convert.ToInt32(q.ExecuteScalar()) == rows - 1);
        }
    }

    public static void Main(string[] args)
    {
        provider = args[0];
#if !NATIVE
        if (provider == "Managed" && args.Length >= 4)
        {
            string mode = args[args.Length - 1];
            if (mode == "--shadow" || mode == "--safe")
            {
                shadow = mode == "--shadow";
                if (mode == "--safe")
                    AppContext.SetSwitch("System.Data.SqlServerCe.Managed.SafeFileReplacement", true);
                Array.Resize(ref args, args.Length - 1);
            }
        }
#endif
        if (args.Length == 4 && args[3] == "--memory")
        {
            memory = new MemoryProbe();
            Array.Resize(ref args, 3);
        }
        if (args[1] == "--transactions") { ProbeTransactions(args[2]); return; }
        if (args[1] == "--features") { ProbeFeatures(args[2]); return; }
        if (args[1] == "--writer") { CrashWriter(args[2]); return; }
        if (args[1] == "--reopen") { VerifyCrash(args[2]); return; }
        Console.Error.WriteLine("{0} {1} {2}-bit", provider, Environment.Version, IntPtr.Size * 8);
        if (args.Length == 3 && args[1] == "--queries") { QueryProbe(args[2]); return; }
        if (args.Length == 4 && args[3] == "--ranges-from")
        {
            rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            if (rows < 28000 || !File.Exists(args[2])) throw new ArgumentException("Expected a seed with at least 28,000 rows.");
            allocations = true;
            Console.WriteLine("Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes");
            using (var db = Connect(args[2]))
            {
                db.Open();
                foreach (int count in new[] { 1000, 10, 100, 4000 })
                {
                    string name = "Range" + count;
                    for (run = -14; run <= 101; run++)
                        Read(db, rows / 2 + (run - 1) * 100, count, true, name);
                }
            }
            return;
        }
#if !NATIVE
        if (provider == "Managed" && args.Length == 4 && args[3] == "--retained")
        {
            retained = true;
            Console.WriteLine("Provider,Rows,Run,LiveManagedDeltaBytes");
            Array.Resize(ref args, 3);
        }
        if (provider == "Managed" && args.Length == 4 && args[3] == "--allocations")
        {
            allocations = true;
            Console.WriteLine("Provider,Rows,Run,Workload,Milliseconds,AllocatedBytes");
            Array.Resize(ref args, 3);
        }
#endif
        if (args.Length == 4 && args[3] == "--create-commit-seed")
        {
            rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            if (rows < 9 || File.Exists(args[2])) throw new ArgumentException("Expected a new database file and at least nine rows.");
            Run(args[2], seedOnly: true);
            return;
        }
        if (args.Length == 5 && args[3] == "--opens-from")
        {
            rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            if (rows < 1) throw new ArgumentException("Expected a non-empty seed.");
#if NATIVE
            MeasureOpens(args[2], args[4], false);
#else
            MeasureOpens(args[2], args[4], shadow);
#endif
            return;
        }
        if (args.Length == 5 && (args[3] == "--append-close-from" || args[3] == "--append-tx-close-from"))
        {
            rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            if (!Ce || rows < 1 || rows > int.MaxValue - 16) throw new ArgumentException("Expected a non-empty CE seed.");
            MeasureAppendClose(args[2], args[4], args[3] == "--append-tx-close-from");
            return;
        }
        if (args.Length == 5 && (args[3] == "--point-close-from" || args[3] == "--batch-close-from"))
        {
            rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            if (!Ce || rows < 9) throw new ArgumentException("Expected a CE seed with at least nine rows.");
            if (args[3] == "--batch-close-from" && rows < 10) throw new ArgumentException("Expected at least ten rows.");
            MeasurePointClose(args[2], args[4], args[3] == "--batch-close-from");
            return;
        }
        if (args.Length == 5 && args[3] == "--commits-from")
        {
            rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            if (!Ce || rows < 9) throw new ArgumentException("Expected a CE seed with at least nine rows.");
            MeasureCommits(args[2], args[4]);
            return;
        }
        if (args.Length == 4 && args[3] == "--commits")
        {
            rows = int.Parse(args[1], CultureInfo.InvariantCulture);
            if (rows < 9) throw new ArgumentException("Expected at least nine rows.");
            MeasureCommits(args[2]);
            return;
        }
        if (args.Length != 3)
        {
            if (provider != "Managed" || args.Length != 5 || args[3] != "--buffer-kib")
                throw new ArgumentException("Expected Managed, row count, directory and --buffer-kib <size>.");
            bufferKiB = int.Parse(args[4], CultureInfo.InvariantCulture);
            Console.Error.WriteLine("Max Buffer Size = {0} KiB", bufferKiB);
        }
        for (run = 0; run <= 3; run++)
        {
            rows = run == 0 ? 5000 : int.Parse(args[1], CultureInfo.InvariantCulture);
            string path = Path.Combine(args[2], Guid.NewGuid() + (Ce ? ".sdf" : ".db"));
            try { Run(path); }
            finally { File.Delete(path); }
        }
    }
}
