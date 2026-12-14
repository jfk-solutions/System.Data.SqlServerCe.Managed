using System;
using System.Data.Common;
using System.IO;
using System.Threading;

// Also compiled by the .NET Framework compiler for the reference provider.
public static partial class Program
{
    static void Execute(DbConnection db, string sql, DbTransaction tx = null)
    {
        using (var q = Query(db, sql, tx)) q.ExecuteNonQuery();
    }

    static object Scalar(DbConnection db, string sql, DbTransaction tx = null)
    {
        using (var q = Query(db, sql, tx)) return q.ExecuteScalar();
    }

    static void Feature(string name, Action test)
    {
        string outcome = "Passed";
        try { test(); }
        catch (DbException e) { outcome = e.GetType().Name; }
        catch (NotSupportedException) { outcome = "NotSupported"; }
        Console.WriteLine("{0},{1},{2}", provider, name, outcome);
    }

    static void ProbeFeatures(string root)
    {
        string path = Path.Combine(root, Guid.NewGuid() + (Ce ? ".sdf" : ".db"));
        using (var db = Connect(path))
        {
            if (Ce) using (var engine = new System.Data.SqlServerCe.SqlCeEngine(db.ConnectionString)) engine.CreateDatabase();
            db.Open();
            Feature("DataAdapter", delegate {
                var type = db.GetType();
                var adapter = type.Assembly.GetType(type.FullName.Replace("Connection", "DataAdapter"));
                if (adapter == null || !typeof(DbDataAdapter).IsAssignableFrom(adapter))
                    throw new NotSupportedException();
                using (var instance = (DbDataAdapter)Activator.CreateInstance(adapter)) Check(instance != null);
            });
            if (!Ce) Execute(db, "PRAGMA foreign_keys=ON");
            Execute(db, "CREATE TABLE Entries (Id int NOT NULL PRIMARY KEY, V int NOT NULL)");
            Execute(db, "INSERT INTO Entries (Id,V) VALUES (1,7)");
            Feature("Aggregate", delegate {
                Check(Convert.ToInt32(Scalar(db, "SELECT SUM(V) FROM Entries GROUP BY Id HAVING COUNT(*)=1")) == 7);
            });
            Feature("CaseJoin", delegate {
                Check(Convert.ToInt32(Scalar(db, "SELECT CASE WHEN b.Id IS NULL THEN 7 ELSE 0 END FROM Entries a LEFT JOIN Entries b ON a.Id=b.V")) == 7);
            });
            Feature("Apply", delegate {
                Check(Convert.ToInt32(Scalar(db, "SELECT b.V FROM Entries a CROSS APPLY (SELECT e.V FROM Entries e WHERE e.Id=a.Id) b")) == 7);
            });
            Feature("CTE", delegate {
                Check(Convert.ToInt32(Scalar(db, "WITH T AS (SELECT V FROM Entries) SELECT V FROM T")) == 7);
            });
            Feature("Window", delegate {
                Check(Convert.ToInt32(Scalar(db, "SELECT ROW_NUMBER() OVER (ORDER BY Id) FROM Entries")) == 1);
            });
            Feature("View", delegate {
                Execute(db, "CREATE VIEW EntryView AS SELECT V FROM Entries");
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM EntryView")) == 7);
                Execute(db, "DROP VIEW EntryView");
            });
            Feature("Trigger", delegate {
                Execute(db, "CREATE TRIGGER Echo AFTER INSERT ON Entries BEGIN UPDATE Entries SET V=9 WHERE Id=new.Id; END");
                Execute(db, "INSERT INTO Entries VALUES (2,1)");
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=2")) == 9);
                Execute(db, "DROP TRIGGER Echo");
                Execute(db, "DELETE FROM Entries WHERE Id=2");
            });
            Feature("ForeignKey", delegate {
                Execute(db, "CREATE TABLE Child (K int REFERENCES Entries(Id) ON DELETE CASCADE)");
                Execute(db, "INSERT INTO Entries VALUES (3,1)");
                Execute(db, "INSERT INTO Child VALUES (3)");
                Execute(db, "DELETE FROM Entries WHERE Id=3");
                Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Child")) == 0);
                Execute(db, "DROP TABLE Child");
            });
            Feature("Alter", delegate {
                Execute(db, "ALTER TABLE Entries ADD Extra int NULL");
                Execute(db, "ALTER TABLE Entries DROP COLUMN Extra");
            });
            Feature("Rename", delegate {
                Execute(db, "ALTER TABLE Entries RENAME COLUMN V TO Amount");
                Execute(db, "ALTER TABLE Entries RENAME COLUMN Amount TO V");
            });
            Feature("AlterType", delegate { Execute(db, "ALTER TABLE Entries ALTER COLUMN V bigint NOT NULL"); });
            Feature("Index", delegate {
                Execute(db, "CREATE INDEX IX_V ON Entries(V)");
                Execute(db, Ce ? "DROP INDEX Entries.IX_V" : "DROP INDEX IX_V");
            });
            Feature("RollbackDDL", delegate {
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, "CREATE TABLE TempEntry (Id int)", tx);
                    Execute(db, "DROP TABLE Entries", tx);
                    tx.Rollback();
                }
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1")) == 7);
                Execute(db, "CREATE TABLE TempEntry (Id int)");
            });
            Feature("RollbackDML", delegate {
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, "UPDATE Entries SET V=12 WHERE Id=1", tx);
                    Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1", tx)) == 12);
                    tx.Rollback();
                }
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1")) == 7);
            });
            Feature("Savepoint", delegate {
                using (var tx = db.BeginTransaction())
                {
                    Execute(db, "SAVEPOINT stage", tx);
                    Execute(db, "UPDATE Entries SET V=9 WHERE Id=1", tx);
                    Execute(db, "ROLLBACK TO stage", tx);
                    Execute(db, "RELEASE stage", tx);
                    Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1", tx)) == 7);
                    tx.Rollback();
                }
            });
            Feature("Upsert", delegate {
                Execute(db, "INSERT INTO Entries (Id,V) VALUES (1,9) ON CONFLICT(Id) DO UPDATE SET V=excluded.V");
                Check(Convert.ToInt32(Scalar(db, "SELECT V FROM Entries WHERE Id=1")) == 9);
            });
            Feature("Returning", delegate {
                Check(Convert.ToInt32(Scalar(db, "UPDATE Entries SET V=7 WHERE Id=1 RETURNING V")) == 7);
            });
            if (!Ce)
            {
                Feature("Integrity", delegate { Check((string)Scalar(db, "PRAGMA integrity_check") == "ok"); });
                Feature("WAL", delegate { Check((string)Scalar(db, "PRAGMA journal_mode=WAL") == "wal"); });
                Feature("Backup", delegate {
                    using (var copy = Connect(path + ".copy"))
                    {
                        copy.Open();
#if !NATIVE
                        if (provider == "Microsoft.Data.Sqlite")
                            ((Microsoft.Data.Sqlite.SqliteConnection)db).BackupDatabase((Microsoft.Data.Sqlite.SqliteConnection)copy);
                        else
                            ((System.Data.SQLite.SQLiteConnection)db).BackupDatabase((System.Data.SQLite.SQLiteConnection)copy, "main", "main", -1, null, 0);
#endif
                        Check(Convert.ToInt32(Scalar(copy, "SELECT V FROM Entries WHERE Id=1")) == 7);
                    }
                });
            }
        }
        if (Ce) Feature("Integrity", delegate {
            using (var e = new System.Data.SqlServerCe.SqlCeEngine("Data Source=" + path)) Check(e.Verify());
        });
    }

    // Only the parent harness terminates this disposable writer, after the marker.
    static void CrashWriter(string path)
    {
        if (File.Exists(path)) throw new IOException("Expected a fresh database path.");
        using (var db = Connect(path))
        {
            if (Ce) using (var e = new System.Data.SqlServerCe.SqlCeEngine(db.ConnectionString)) e.CreateDatabase();
            db.Open();
            if (!Ce)
            {
                Check((string)Scalar(db, "PRAGMA journal_mode=DELETE") == "delete");
                Execute(db, "PRAGMA synchronous=FULL");
            }
            Execute(db, "CREATE TABLE Entries (Id int NOT NULL PRIMARY KEY)");
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "INSERT INTO Entries VALUES (1)", tx);
                Commit(tx);
            }
            using (var tx = db.BeginTransaction())
            {
                Execute(db, "INSERT INTO Entries VALUES (2)", tx);
                Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Entries", tx)) == 2);
                File.WriteAllText(path + ".ready", "ready");
                Thread.Sleep(60000);
            }
        }
    }

    static void VerifyCrash(string path)
    {
        using (var db = Connect(path))
        {
            db.Open();
            Check(Convert.ToInt32(Scalar(db, "SELECT COUNT(*) FROM Entries")) == 1);
            Check(Convert.ToInt32(Scalar(db, "SELECT Id FROM Entries")) == 1);
            Console.WriteLine("{0},WriterExit,Passed", provider);
        }
    }
}
