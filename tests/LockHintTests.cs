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

#if NET8_0_OR_GREATER
    static void CheckExtensions(SqlCeConnection db, SqlCeConnection peer, string cs)
    {
        using var third = new SqlCeConnection(cs + ";Default Lock Timeout=5000");
        third.Open();
        using var a = db.CreateCommand();
        using var b = peer.CreateCommand();
        using var c = third.CreateCommand();
        static object? Read(SqlCeCommand command, string sql)
        {
            command.CommandText = sql;
            return command.ExecuteScalar();
        }
        void Immediate(string sql)
        {
            long start = Environment.TickCount64;
            try { Read(c, sql); throw new Exception("Missed NOWAIT conflict " + sql); }
            catch (SqlCeLockTimeoutException e) when (e.NativeError == 25090)
            {
                Check(Environment.TickCount64 - start < 2000, "NOWAIT waited for the configured timeout.");
            }
        }
        const string first = "SELECT TOP (1) Id FROM T ORDER BY Id FOR UPDATE SKIP LOCKED";
        const string skip = "SELECT TOP (1) Id FROM T WITH (UPDLOCK, READPAST) ORDER BY Id";
        const string observe = "SELECT TOP (1) Id FROM T WITH (READPAST) ORDER BY Id";
        try { Read(a, first); throw new Exception("Update reservation without transaction."); }
        catch (InvalidOperationException) { }
        using (var tx = db.BeginTransaction())
        using (var other = peer.BeginTransaction())
        using (var watch = third.BeginTransaction())
        {
            a.Transaction = tx;
            b.Transaction = other;
            c.Transaction = watch;
            Check(Read(a, "SELECT V FROM T WHERE Id=1 FOR UPDATE;") is 1, "First claim.");
            Check(Read(c, observe) is 2, "READPAST should skip a reservation without claiming the next row.");
            Immediate("SELECT V FROM T WHERE Id=1 FOR UPDATE NOWAIT");
            Immediate("SELECT V FROM T WITH (UPDLOCK, NOWAIT) WHERE Id=1");
            Check(Read(b, skip) is 2 && Read(b, first) is 2, "Independent claim and own lock.");
            Check(Read(c, first) == null && Read(c, observe) == null, "All rows reserved.");
            tx.Rollback();
            Check(Read(c, first) is 1, "Rollback did not release first claim.");
            other.Commit();
            Check(Read(c, "SELECT Id FROM T WHERE Id=2 FOR UPDATE NOWAIT") is 2, "Commit did not release second claim.");
            watch.Rollback();
        }
        using (var tx = db.BeginTransaction())
        using (var watch = third.BeginTransaction())
        {
            a.Transaction = tx;
            c.Transaction = watch;
            a.CommandText = "UPDATE T SET V=7 WHERE Id=2";
            Check(a.ExecuteNonQuery() == 1, "Pending write.");
            b.Transaction = null;
            Check(Read(b, "SELECT Id FROM T WITH (READPAST) WHERE Id=2") == null, "Autocommit READPAST.");
            Immediate("SELECT Id FROM T WITH (NOWAIT) WHERE Id=2");
            Immediate("SELECT Id FROM T ORDER BY Id FOR UPDATE NOWAIT");
            Attempt(peer, "UPDATE", 1, false);
            Check(Read(c, "SELECT TOP (1) Id FROM T ORDER BY Id DESC FOR UPDATE SKIP LOCKED") is 1,
                "TOP applied before skipping a pending write.");
            tx.Commit();
            Check(Read(c, "SELECT V FROM T WHERE Id=2 FOR UPDATE") is 7, "Stale value after commit.");
            watch.Commit();
        }
        using (var tx = db.BeginTransaction())
        using (var other = peer.BeginTransaction())
        {
            a.Transaction = tx;
            b.Transaction = other;
            using var start = new System.Threading.Barrier(2);
            object? Claim(SqlCeCommand command)
            {
                Check(start.SignalAndWait(5000), "Worker failed to start.");
                return Read(command, first);
            }
            var worker = System.Threading.Tasks.Task.Run(() => Claim(a));
            object? second = Claim(b);
            Check((worker.GetAwaiter().GetResult(), second) is (1, 2) or (2, 1), "Concurrent claims overlapped.");
            tx.Rollback();
            other.Rollback();
        }
        using (var tx = db.BeginTransaction())
        using (var other = peer.BeginTransaction())
        {
            a.Transaction = tx;
            b.Transaction = other;
            Check(Read(a, "SELECT Id FROM T WITH (TABLOCK,UPDLOCK) WHERE Id=1") is 1, "Table reservation.");
            Check(Read(b, first) == null, "Skipped through a table reservation.");
            tx.Commit();
            Check(Read(b, first) is 1, "Table reservation was not released.");
            other.Rollback();
        }
        a.Transaction = null;
        a.CommandText = "CREATE TABLE NoKey(Id int)";
        a.ExecuteNonQuery();
        using (var tx = db.BeginTransaction())
        {
            a.Transaction = tx;
            foreach (string sql in new[] {
                "SELECT Id FROM NoKey FOR UPDATE",
                "SELECT COUNT(*) FROM T FOR UPDATE", "SELECT DISTINCT Id FROM T FOR UPDATE",
                "SELECT x.Id FROM T x JOIN T y ON x.Id=y.Id FOR UPDATE",
                "SELECT Id FROM T WITH (NOLOCK) FOR UPDATE", "SELECT Id FROM T WITH (NOWAIT, READPAST)",
                "SELECT Id FROM T WITH (TABLOCK,READPAST)", "SELECT Id FROM T WHERE Id=1 FOR UPDATE SKIP LOCKED NOWAIT" })
            {
                try { Read(a, sql); throw new Exception("Accepted unsupported locking read " + sql); }
                catch (NotSupportedException) { }
                catch (SqlCeException e) when (e.NativeError is 25501 or 25578) { }
            }
            Attempt(peer, "UPDATE", 1, false);
            tx.Rollback();
        }
    }
#endif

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
                using (var write = peer.CreateCommand())
                {
                    q.Parameters.AddWithValue("@id", 1);
                    write.CommandText = "UPDATE T SET V=? WHERE Id=?";
                    write.Parameters.AddWithValue("@v", 9);
                    write.Parameters.AddWithValue("@key", 2);
                    foreach (string condition in new[] { "Id=?", "Id=@id", "((Id=?))", "T.Id=?", "Id=? ORDER BY Id" })
                    using (var tx = db.BeginTransaction())
                    {
                        q.Transaction = tx;
                        q.CommandText = "SELECT V FROM T WITH (UPDLOCK) WHERE " + condition;
                        Check(Equals(q.ExecuteScalar(), 1), condition);
                        foreach (int id in new[] { 2, 1 })
                        using (var other = peer.BeginTransaction())
                        {
                            write.Transaction = other;
                            write.Parameters[1].Value = id;
                            try { Check(write.ExecuteNonQuery() == 1 && id == 2, "Unprotected key " + condition); }
                            catch (SqlCeException e) { Check(id == 1 && e.NativeError == 25090, condition + " " + e.NativeError); }
                            other.Rollback();
                        }
                        tx.Rollback();
                    }
                    q.Parameters.Clear();
                }
#if NET8_0_OR_GREATER
                CheckExtensions(db, peer, cs);
#else
                foreach (string suffix in new[] { "FOR UPDATE", "FOR UPDATE NOWAIT", "FOR UPDATE SKIP LOCKED",
                    "WITH (NOWAIT)", "WITH (READPAST)", "WITH (UPDLOCK, NOWAIT)" })
                {
                    q.CommandText = "SELECT V FROM T " + suffix;
                    try { q.ExecuteScalar(); throw new Exception("Expected unsupported syntax " + suffix); }
                    catch (SqlCeException e) { Check(e.NativeError == (suffix.StartsWith("FOR") ? 25501 : 25576), suffix); }
                }
#endif
            }
        }
        finally { File.Delete(path); }
    }
}
