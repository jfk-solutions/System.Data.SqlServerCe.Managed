using System;
using System.Data.SqlServerCe;
using System.IO;

public static class LockHintTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Attempt(SqlCeConnection peer, string operation, int id, bool blocked)
    {
        using (var tx = peer.BeginTransaction())
        using (var q = peer.CreateCommand())
        {
            q.Transaction = tx;
            bool write = operation == "UPDATE";
            q.CommandText = (write ? "UPDATE T SET V=9" : "SELECT V FROM T " + operation) + " WHERE Id=" + id;
            bool timedOut = false;
            try
            {
                if (write) Check(q.ExecuteNonQuery() == 1, q.CommandText);
                else Check(q.ExecuteScalar() != null, q.CommandText);
            }
            catch (SqlCeException e)
            {
                if (e.NativeError != 25090) throw;
                timedOut = true;
            }
            Check(timedOut == blocked, q.CommandText + " expected blocked=" + blocked);
            tx.Rollback();
        }
    }

    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Default Lock Timeout=100";
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var peer = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                peer.Open();
                foreach (string sql in new[] { "CREATE TABLE T(Id int PRIMARY KEY,V int)",
                    "INSERT INTO T VALUES(1,1)", "INSERT INTO T VALUES(2,2)" })
                {
                    q.CommandText = sql;
                    q.ExecuteNonQuery();
                }
                foreach (string hint in new[] { "UPDLOCK", "ROWLOCK,UPDLOCK", "HOLDLOCK", "XLOCK",
                    "HOLDLOCK,UPDLOCK", "TABLOCK,UPDLOCK", "PAGLOCK,UPDLOCK" })
                {
                    bool broad = hint.StartsWith("TABLOCK") || hint.StartsWith("PAGLOCK");
                    using (var tx = db.BeginTransaction())
                    {
                        q.Transaction = tx;
                        q.CommandText = "SELECT V FROM T WITH (" + hint + ") WHERE Id=1";
                        Check(Equals(q.ExecuteScalar(), 1), hint);
                        Attempt(peer, "", 1, false);
                        Attempt(peer, "WITH (UPDLOCK)", 1, hint != "HOLDLOCK");
                        Attempt(peer, "WITH (UPDLOCK)", 2, broad);
                        Attempt(peer, "WITH (HOLDLOCK)", 1, hint == "XLOCK");
                        Attempt(peer, "WITH (XLOCK)", 1, true);
                        Attempt(peer, "WITH (XLOCK)", 2, broad);
                        Attempt(peer, "UPDATE", 2, broad);
                        Attempt(peer, "UPDATE", 1, true);
                        if (broad || hint == "XLOCK") tx.Commit();
                        else tx.Rollback();
                    }
                    Attempt(peer, "UPDATE", 1, false);
                }
            }
        }
        finally { File.Delete(path); }
    }
}
