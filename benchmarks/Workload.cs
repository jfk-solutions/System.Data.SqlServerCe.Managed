using System;
using System.Data;
using System.Data.SqlServerCe;
using System.Diagnostics;
using System.Globalization;
using System.IO;

// Compile once against CE 4. Run the same IL under Framework and modern .NET.
public class Workload
{
    const int Rows = 5000;
    const string Batch = "System.Data.SqlServerCe.Managed.BatchResultSetInserts";
    static string Payload(int id) { return "Item" + id.ToString("D6") + new string('x', 54); }
    static void Check(bool success) { if (!success) throw new Exception("Incorrect workload result."); }

    static void Insert(SqlCeConnection db, int start, int count, bool transaction)
    {
        using (var tx = transaction ? db.BeginTransaction() : null)
        {
            using (var cmd = new SqlCeCommand("SELECT * FROM Entries", db, tx))
            using (var rs = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                for (int id = start; id < start + count; id++)
                {
                    var row = rs.CreateRecord();
                    row.SetValues(new object[] { id, Payload(id) });
                    rs.Insert(row);
                }
            }
            if (tx != null) tx.Commit(CommitMode.Immediate);
        }
    }

    static void Create(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var q = new SqlCeCommand("CREATE TABLE Entries (Id int NOT NULL CONSTRAINT PKEntries PRIMARY KEY, Payload nvarchar(80))", db))
                q.ExecuteNonQuery();
            Insert(db, 0, Rows, true);
        }
    }

    static void Measure(string name, int count, Action action)
    {
        var clock = Stopwatch.StartNew();
        action();
        clock.Stop();
        Console.WriteLine("{0},{1},{2}", name, count, clock.Elapsed.TotalMilliseconds.ToString("F4", CultureInfo.InvariantCulture));
    }

    static void MeasureClose(string seed, bool interval, bool synchronous = false)
    {
        string path = seed + "." + Guid.NewGuid() + ".sdf";
        File.Copy(seed, path);
        var cs = new SqlCeConnectionStringBuilder { DataSource = path };
        if (interval) cs.FlushInterval = 10;
        using (var db = new SqlCeConnection(cs.ConnectionString))
        {
            db.Open();
            Measure(synchronous ? "InsertSyncAndClose" : interval ? "InsertIntervalAndClose" : "InsertDefaultAndClose", 20, delegate {
                Insert(db, Rows, 20, false);
                db.Close();
            });
            db.Open();
            using (var check = new SqlCeCommand("SELECT COUNT(*) FROM Entries", db))
                Check((int)check.ExecuteScalar() == Rows + 20);
        }
    }

    static void MeasureBulk(string seed, string mode)
    {
        const int count = 2000;
        string path = seed + "." + Guid.NewGuid() + ".sdf";
        File.Copy(seed, path);
        using (var db = new SqlCeConnection(new SqlCeConnectionStringBuilder { DataSource = path }.ConnectionString))
        {
            db.Open();
            if (mode == "OptIn") AppContext.SetSwitch(Batch, true);
            try
            {
                Measure("Bulk" + mode + "AndClose", count, delegate {
                    Insert(db, Rows, count, mode == "Transaction");
                    db.Close();
                });
            }
            finally { if (mode == "OptIn") AppContext.SetSwitch(Batch, false); }
            db.Open();
            using (var q = new SqlCeCommand("SELECT Id, Payload FROM Entries WHERE Id >= " + Rows.ToString(CultureInfo.InvariantCulture) + " ORDER BY Id", db))
            using (var reader = q.ExecuteReader())
            {
                for (int id = Rows; id < Rows + count; id++)
                    Check(reader.Read() && reader.GetInt32(0) == id && reader.GetString(1) == Payload(id));
                Check(!reader.Read());
            }
        }
    }

    static void Run(string cs, bool managed)
    {
        using (var db = new SqlCeConnection(cs))
        {
            Measure("Open", 1, db.Open);
            Measure("Scan", Rows, delegate {
                using (var q = new SqlCeCommand("SELECT Id, Payload FROM Entries", db))
                using (var r = q.ExecuteReader())
                {
                    long sum = 0;
                    while (r.Read()) sum += r.GetInt32(0) + r.GetString(1).Length;
                    Check(sum == (long)Rows * (Rows - 1) / 2 + Rows * 64);
                }
            });
            Measure("SelectById", 50, delegate {
                using (var q = new SqlCeCommand("SELECT Payload FROM Entries WHERE Id=@id", db))
                {
                    var p = q.Parameters.Add("@id", SqlDbType.Int);
                    for (int i = 0; i < 50; i++)
                    {
                        int id = i * 997 % Rows;
                        p.Value = id;
                        Check((string)q.ExecuteScalar() == Payload(id));
                    }
                }
            });
            Measure("IndexSeek", 500, delegate {
                using (var q = new SqlCeCommand("Entries", db) { CommandType = CommandType.TableDirect, IndexName = "PKEntries" })
                using (var r = q.ExecuteReader())
                    for (int i = 0; i < 500; i++)
                    {
                        int id = i * 997 % Rows;
                        Check(r.Seek(DbSeekOptions.FirstEqual, id) && r.Read() && r.GetString(1) == Payload(id));
                    }
            });
            Measure("InsertTransaction", 2000, delegate { Insert(db, Rows, 2000, true); });
            Measure("InsertDefault", 20, delegate { Insert(db, Rows + 2000, 20, false); });
            Measure("UpdateTransaction", 10, delegate {
                using (var tx = db.BeginTransaction())
                using (var q = new SqlCeCommand("UPDATE Entries SET Payload='Changed' WHERE Id=@id", db, tx))
                {
                    var p = q.Parameters.Add("@id", SqlDbType.Int);
                    for (int i = 0; i < 10; i++) { p.Value = i; Check(q.ExecuteNonQuery() == 1); }
                    tx.Commit(CommitMode.Immediate);
                }
            });
            Measure("DeleteTransaction", 10, delegate {
                using (var tx = db.BeginTransaction())
                using (var q = new SqlCeCommand("DELETE FROM Entries WHERE Id=@id", db, tx))
                {
                    var p = q.Parameters.Add("@id", SqlDbType.Int);
                    for (int i = 1001; i <= 1010; i++) { p.Value = i; Check(q.ExecuteNonQuery() == 1); }
                    tx.Commit(CommitMode.Immediate);
                }
            });
            if (managed)
            {
                AppContext.SetSwitch(Batch, true);
                try { Measure("InsertOptIn", 2000, delegate { Insert(db, Rows + 2020, 2000, false); }); }
                finally { AppContext.SetSwitch(Batch, false); }
            }
        }
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var q = new SqlCeCommand("SELECT COUNT(*) FROM Entries", db))
            {
                Check((int)q.ExecuteScalar() == Rows + (managed ? 4010 : 2010));
                q.CommandText = "SELECT COUNT(*) FROM Entries WHERE Id BETWEEN 1001 AND 1010";
                Check((int)q.ExecuteScalar() == 0);
                q.CommandText = "SELECT COUNT(*) FROM Entries WHERE Payload='Changed'";
                Check((int)q.ExecuteScalar() == 10);
            }
        }
    }

    public static void Main(string[] args)
    {
        string path = args[1];
        string cs = new SqlCeConnectionStringBuilder { DataSource = path }.ConnectionString;
        if (args[0] == "create") { Create(cs); return; }
        Console.Error.WriteLine("Runtime {0}, {1}-bit, {2} bytes", Environment.Version, IntPtr.Size * 8, new FileInfo(path).Length);
        for (int i = 0; i <= 3; i++)
        {
            Console.WriteLine("Run,{0},0", i);
            if (args[0].EndsWith("-bulk", StringComparison.Ordinal))
            {
                MeasureBulk(path, i % 2 == 0 ? "Transaction" : "Default");
                MeasureBulk(path, i % 2 == 0 ? "Default" : "Transaction");
                if (args[0] == "managed-bulk") MeasureBulk(path, "OptIn");
                continue;
            }
            var copy = path + "." + Guid.NewGuid() + ".sdf";
            File.Copy(path, copy);
            Run(new SqlCeConnectionStringBuilder { DataSource = copy }.ConnectionString, args[0] == "managed");
            MeasureClose(path, i % 2 == 0);
            MeasureClose(path, i % 2 != 0);
            if (args[0] == "managed")
            {
                const string sync = "System.Data.SqlServerCe.Managed.SynchronousWrites";
                AppContext.SetSwitch(sync, true);
                try { MeasureClose(path, false, true); }
                finally { AppContext.SetSwitch(sync, false); }
            }
        }
    }
}
