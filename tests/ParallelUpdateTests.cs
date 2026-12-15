#if NET
#pragma warning disable 8625
#endif
using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

public static class ParallelUpdateTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception("Parallel update: " + message);
    }

    static void Exec(SqlCeConnection db, SqlCeTransaction tx, string text)
    {
        using (var c = new SqlCeCommand(text, db, tx)) c.ExecuteNonQuery();
    }

    static int Read(SqlCeConnection db, SqlCeTransaction tx, int key)
    {
        using (var c = new SqlCeCommand("SELECT V FROM T WHERE Id=" + key, db, tx))
            return Convert.ToInt32(c.ExecuteScalar());
    }

    static void Pair(string cs, bool reverse)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "UPDATE T SET V=0");
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE T SET V=V+1 WHERE Id=1");
                Exec(b, y, "UPDATE T SET V=V+2 WHERE Id=2");
                Check(Read(a, x, 1) == 1 && Read(b, y, 2) == 2, "own edit");
                Check(Read(a, x, 2) == 0 && Read(b, y, 1) == 0, "dirty read");
                try { Exec(b, y, "UPDATE T SET V=99 WHERE Id=1"); throw new Exception("Conflicting write."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "wrong error"); }
                if (reverse)
                {
                    y.Commit(CommitMode.Immediate);
                    Check(Read(a,x,2) == 2, "second commit missing");
                    Exec(a,x,"UPDATE T SET V=V+4 WHERE Id=1");
                    x.Commit();
                }
                else
                {
                    x.Commit();
                    y.Commit(CommitMode.Immediate);
                }
            }
        }
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            Check(Read(db,null,1) == (reverse ? 5 : 1) && Read(db,null,2) == 2, "lost update");
        }
    }

    static void DeleteAfterUpdate(string cs, bool deleteFirst)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE T SET V=100 WHERE Id=1");
                Exec(b, y, "DELETE FROM T WHERE Id=2");
                if (deleteFirst) { y.Commit(); x.Commit(); }
                else { x.Commit(); y.Commit(); }
            }
            using (var q = new SqlCeCommand("SELECT COUNT(*) FROM T", a))
                Check(Convert.ToInt32(q.ExecuteScalar()) == 1 && Read(a, null, 1) == 100, "delete lost update");
            Exec(a, null, "INSERT INTO T VALUES(2,0)");
            using (var tx = a.BeginTransaction())
            {
                Exec(a, tx, "DELETE FROM T WHERE Id=2");
                try { Exec(b, null, "UPDATE T SET V=1 WHERE Id=1"); throw new Exception("Expected index conflict."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "delete timeout"); }
                tx.Rollback();
            }
            Check(Read(a, null, 2) == 0, "delete rollback");
        }
    }

    static void Rollback(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "UPDATE T SET V=0");
            using (var tx = a.BeginTransaction())
            {
                Exec(a, tx, "UPDATE T SET V=10 WHERE Id=1");
                Exec(b, null, "UPDATE T SET V=20 WHERE Id=2");
                Check(Read(a, tx, 2) == 20, "autocommit missing");
                tx.Rollback();
            }
            Check(Read(a, null, 1) == 0 && Read(a, null, 2) == 20, "rollback affected peer");
        }
    }

#if NET
    static void SavepointsAndCommits(string cs)
    {
        using var a = new SqlCeConnection(cs);
        using var b = new SqlCeConnection(cs);
        a.Open();
        b.Open();
        Exec(a, null, "UPDATE T SET V=0");
        using (var tx = a.BeginTransaction())
        {
            Exec(a, tx, "UPDATE T SET V=V+1 WHERE Id=1");
            Exec(a, tx, "SAVEPOINT keep");
            Exec(a, tx, "UPDATE T SET V=V+2 WHERE Id=1");
            Exec(b, null, "UPDATE T SET V=V+4 WHERE Id=2");
            Check(Read(a, tx, 1) == 3, "repeated update");
            Exec(a, tx, "ROLLBACK TO keep");
            Check(Read(a, tx, 1) == 1 && Read(a, tx, 2) == 4, "savepoint lost peer");
            using (var peer = b.BeginTransaction())
            {
                Exec(b, peer, "UPDATE T SET V=V+4 WHERE Id=2");
                try { Exec(a, tx, "UPDATE T SET V=99"); throw new Exception("Concurrent broad update."); }
                catch (SqlCeLockTimeoutException) { }
                peer.Commit();
            }
            Exec(a, tx, "UPDATE T SET V=V+10");
            tx.Commit();
        }
        for (int i = 0; i < 12; i++)
        {
            using var x = a.BeginTransaction();
            using var y = b.BeginTransaction();
            Exec(a, x, "UPDATE T SET V=V+1 WHERE Id=1");
            Exec(b, y, "UPDATE T SET V=V+1 WHERE Id=2");
            System.Threading.Tasks.Parallel.Invoke(() => x.Commit(), () => y.Commit());
        }
        Check(Read(a, null, 1) == 23 && Read(b, null, 2) == 30, "parallel commit lost changes");
    }
#endif

    static void EncryptedText(bool indexed)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Password=parallel;Default Lock Timeout=500";
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var a = new SqlCeConnection(cs))
            using (var b = new SqlCeConnection(cs))
            {
                a.Open();
                b.Open();
                Exec(a, null, "CREATE TABLE Labels (Id bigint PRIMARY KEY, V nvarchar(100))");
                if (indexed) Exec(a, null, "CREATE INDEX IX_Label ON Labels(V)");
                Exec(a, null, "INSERT INTO Labels VALUES (1, 'a')");
                Exec(a, null, "INSERT INTO Labels VALUES (2, 'b')");
                using (var x = a.BeginTransaction())
                using (var y = b.BeginTransaction())
                {
                    Exec(a, x, "UPDATE Labels SET V='same longer text' WHERE Id=1");
                    using (var q = new SqlCeCommand("UPDATE Labels SET V='same longer text' WHERE Id=@id", b, y))
                    {
                        q.Parameters.AddWithValue("@id", 2L);
                        if (indexed)
                        {
                            try { q.ExecuteNonQuery(); throw new Exception("Expected index page conflict."); }
                            catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "index timeout"); }
                            x.Commit();
                        }
                        Check(q.ExecuteNonQuery() == 1, "bigint parameter");
                    }
                    if (!indexed) x.Commit();
                    y.Commit(CommitMode.Immediate);
                }
            }
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using (var q = new SqlCeCommand("SELECT COUNT(*) FROM Labels WHERE V='same longer text'", db))
                    Check(Convert.ToInt32(q.ExecuteScalar()) == 2, "secondary index");
            }
            using (var engine = new SqlCeEngine(cs)) Check(engine.Verify(VerifyOption.Enhanced), "encrypted verify");
        }
        finally { File.Delete(path); }
    }

    public static void Run()
    {
        EncryptedText(false);
        EncryptedText(true);
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Default Lock Timeout=100";
        try
        {
            using (var e = new SqlCeEngine(cs)) e.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                Exec(db,null,"CREATE TABLE T (Id int PRIMARY KEY, V int)");
                Exec(db,null,"INSERT T VALUES (1,0)");
                Exec(db,null,"INSERT T VALUES (2,0)");
            }
            Pair(cs,false);
            Pair(cs,true);
            Rollback(cs);
            DeleteAfterUpdate(cs, false);
            DeleteAfterUpdate(cs, true);
#if NET
            SavepointsAndCommits(cs);
#endif
            using (var e = new SqlCeEngine(cs)) Check(e.Verify(VerifyOption.Enhanced), "verify");
        }
        finally { File.Delete(path); }
    }
}