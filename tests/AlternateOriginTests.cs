using System;
using System.Data.SqlServerCe;
using System.Threading;

public static class AlternateOriginTests
{
    const string Move = "UPDATE RefRoot SET RefNo=9 WHERE Id=101";
    const string Delete = "DELETE FROM RefRoot WHERE Id=102";

    static void Exec(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void Exec(SqlCeConnection db, SqlCeTransaction tx, string sql)
    {
        using (var c = new SqlCeCommand(sql, db, tx))
            if (c.ExecuteNonQuery() != 1) throw new Exception("Expected one affected row for " + sql);
    }

    static void Blocked(SqlCeConnection db, string sql)
    {
        try { Exec(db, sql); }
        catch (SqlCeLockTimeoutException e)
        {
            if (e.NativeError == 25090) return;
            throw;
        }
        throw new Exception("Expected lock timeout for " + sql);
    }

    static void Count(SqlCeConnection db, string sql, int expected)
    {
        using (var c = new SqlCeCommand(sql, db))
            if (Convert.ToInt32(c.ExecuteScalar()) != expected)
                throw new Exception("Unexpected alternate cascade result for " + sql);
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, "CREATE TABLE RefRoot(Id int PRIMARY KEY, RefNo int NOT NULL UNIQUE, V int)");
            Exec(a, "CREATE TABLE RefItems(Id int PRIMARY KEY, K int, V int, " +
                "FOREIGN KEY(K) REFERENCES RefRoot(RefNo) ON UPDATE CASCADE ON DELETE CASCADE)");
            Exec(a, "CREATE TABLE RefNotes(Id int PRIMARY KEY, V int)");
            Exec(a, "INSERT RefRoot VALUES(101,1,0)");
            Exec(a, "INSERT RefRoot VALUES(102,2,0)");
            Exec(a, "INSERT RefItems VALUES(1,1,0)");
            Exec(a, "INSERT RefItems VALUES(2,2,0)");
            Exec(a, "INSERT RefItems VALUES(3,NULL,0)");
            Exec(a, "INSERT RefItems VALUES(4,1,0)");
            Exec(a, "INSERT RefNotes VALUES(1,0)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, Move);
                Blocked(b, "UPDATE RefRoot SET V=99 WHERE Id=101");
                Blocked(b, "UPDATE RefRoot SET RefNo=8 WHERE Id=102");
                Blocked(b, "UPDATE RefItems SET V=99 WHERE Id=1");
                Blocked(b, "UPDATE RefItems SET V=99 WHERE Id=4");
                foreach (int value in new[] { 1, 9, 2 })
                {
                    Blocked(b, "UPDATE RefItems SET K=" + value + " WHERE Id=3");
                    Blocked(b, "INSERT RefItems VALUES(5," + value + ",0)");
                }
                Exec(b, "UPDATE RefRoot SET V=1 WHERE Id=102");
                Exec(b, "UPDATE RefItems SET V=2 WHERE Id=2");
                Exec(b, "UPDATE RefItems SET V=3 WHERE Id=3");
                Exec(b, "INSERT RefItems VALUES(5,NULL,0)");
                Exec(b, "UPDATE RefNotes SET V=1 WHERE Id=1");
                x.Rollback();
            }
            Count(b, "SELECT COUNT(*) FROM RefItems WHERE K=1", 2);
            Count(b, "SELECT COUNT(*) FROM RefRoot WHERE Id=101 AND RefNo=1", 1);
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, Move);
                Exec(b, y, "UPDATE RefRoot SET V=V+1 WHERE Id=102");
                Exec(b, y, "UPDATE RefItems SET V=V+1 WHERE Id=2");
                y.Commit();
                x.Commit();
            }
            Count(a, "SELECT COUNT(*) FROM RefItems WHERE K=9", 2);
            Count(a, "SELECT COUNT(*) FROM RefRoot WHERE Id=102 AND RefNo=2 AND V=2", 1);
        }

        string wait = new SqlCeConnectionStringBuilder(cs) { DefaultLockTimeout = 5000 }.ConnectionString;
        WaitForMove(wait, false);
        WaitForMove(wait, true);

        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, Delete);
                Blocked(b, "UPDATE RefRoot SET V=99 WHERE Id=101");
                Blocked(b, "UPDATE RefItems SET V=99 WHERE Id=1");
                Blocked(b, "UPDATE RefItems SET V=99 WHERE Id=2");
                Blocked(b, "INSERT RefItems VALUES(6,NULL,0)");
                Exec(b, "UPDATE RefNotes SET V=V+1 WHERE Id=1");
                x.Rollback();
            }
            Count(a, "SELECT COUNT(*) FROM RefItems WHERE Id=2 AND K=2 AND V=3", 1);
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, Delete);
                Exec(b, "UPDATE RefNotes SET V=V+1 WHERE Id=1");
                x.Commit();
            }
            Verify(b);
        }
    }

    // Both workers request RefNo 11. The first move creates it and the
    // second retires it. Resolve the reference after the wait in both cases.
    static void WaitForMove(string cs, bool retire)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        using (var started = new ManualResetEventSlim())
        {
            a.Open();
            b.Open();
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, retire ? Move : "UPDATE RefRoot SET RefNo=11 WHERE Id=101");
#if NET
                Exception? failure = null;
#else
                Exception failure = null;
#endif
                var worker = new Thread(() =>
                {
                    try
                    {
                        using (var y = b.BeginTransaction())
                        {
                            started.Set();
                            Exec(b, y, retire ? "UPDATE RefItems SET K=11 WHERE Id=5" : "UPDATE RefItems SET K=11 WHERE Id=3");
                            y.Commit();
                        }
                    }
                    catch (Exception ex) { failure = ex; started.Set(); }
                });
                worker.Start();
                started.Wait();
                bool early = worker.Join(75);
                x.Commit(CommitMode.Immediate);
                worker.Join();
                if (early) throw new Exception("Alternate reference did not wait.", failure);
                if (retire ? !(failure is SqlCeException && ((SqlCeException)failure).NativeError == 25026) : failure != null)
                    throw new Exception("Unexpected alternate reference after parent commit.", failure);
            }
            Count(a, retire ? "SELECT COUNT(*) FROM RefItems WHERE K=9" : "SELECT COUNT(*) FROM RefItems WHERE K=11", 3);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        Count(db, "SELECT COUNT(*) FROM RefRoot", 1);
        Count(db, "SELECT COUNT(*) FROM RefRoot WHERE Id=101 AND RefNo=9 AND V=0", 1);
        Count(db, "SELECT COUNT(*) FROM RefItems", 4);
        Count(db, "SELECT COUNT(*) FROM RefItems WHERE (Id IN (1,4) AND K=9 AND V=0) OR " +
            "(Id=3 AND K=9 AND V=3) OR (Id=5 AND K IS NULL AND V=0)", 4);
        Count(db, "SELECT COUNT(*) FROM RefNotes WHERE Id=1 AND V=3", 1);
    }
}
