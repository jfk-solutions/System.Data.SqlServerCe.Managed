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

    static void ScalarAssignments(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE ExprRows(Id int PRIMARY KEY, V int, Label nvarchar(20))");
            Exec(a, null, "INSERT ExprRows VALUES(1,10,'abcdef')");
            Exec(a, null, "INSERT ExprRows VALUES(2,20,'uvwxyz')");
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                using (var c = new SqlCeCommand(
                    "UPDATE ExprRows SET Label=UPPER(SUBSTRING(Label,2,3)), V=(V+?)*2 WHERE Id=?", a, x))
                {
                    c.Parameters.AddWithValue("delta", 3);
                    c.Parameters.AddWithValue("key", 1);
                    Check(c.ExecuteNonQuery() == 1, "scalar positional update");
                }
                Exec(b, y, "UPDATE ExprRows SET V=(V-1)*2, Label=UPPER(SUBSTRING(Label,3,2)) WHERE Id=2");
                try { Exec(b, y, "UPDATE ExprRows SET V=99 WHERE Id=1"); throw new Exception("Scalar update conflict."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "scalar update timeout"); }
                y.Commit();
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE ExprRows SET V=(V+1)*2, Label=LOWER(SUBSTRING(Label,2,1)) WHERE Id=2");
                CheckIndexTimeout(b, "UPDATE ExprRows SET V=99 WHERE Id=2");
                Exec(b, null, "UPDATE ExprRows SET V=V+1 WHERE Id=1");
                x.Rollback();
            }
            VerifyScalarAssignments(b);
        }
    }

    static void VerifyScalarAssignments(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT Id,V,Label FROM ExprRows ORDER BY Id", db))
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 1 && r.GetInt32(1) == 27 && r.GetString(2) == "BCD", "scalar commit");
            Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == 38 && r.GetString(2) == "WX", "scalar rollback");
            Check(!r.Read(), "extra scalar row");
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

    static void InsertAfterUpdate(string cs, bool insertFirst)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "UPDATE T SET V=0 WHERE Id=1");
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE T SET V=V+1 WHERE Id=1");
                try { Exec(b, y, "INSERT INTO T VALUES(1,111)"); throw new Exception("Expected duplicate."); }
                catch (SqlCeException ex) { Check(ex.NativeError == 25016, "duplicate while updated"); }
                Exec(b, y, "INSERT INTO T VALUES(3,30)");
                Exec(b, y, "INSERT INTO T VALUES(4,40)");
                if (insertFirst) { y.Commit(); x.Commit(); }
                else { x.Commit(); y.Commit(); }
            }
            Check(Read(a, null, 1) == 1 && Read(a, null, 3) == 30 && Read(a, null, 4) == 40, "insert lost update");
            Exec(a, null, "DELETE FROM T WHERE Id>2");
            using (var tx = a.BeginTransaction())
            {
                Exec(a, tx, "INSERT INTO T VALUES(3,30)");
                try { Exec(b, null, "INSERT INTO T VALUES(4,40)"); throw new Exception("Expected insert conflict."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "insert timeout"); }
                try { Exec(b, null, "UPDATE T SET V=5 WHERE Id=1"); throw new Exception("Expected update conflict."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "update timeout"); }
                Exec(b, null, "INSERT INTO OtherRows VALUES(1,10)");
                tx.Rollback();
            }
            using (var q = new SqlCeCommand("SELECT V FROM OtherRows WHERE Id=1", a))
                Check(Convert.ToInt32(q.ExecuteScalar()) == 10, "rollback affected other table");
            Exec(a, null, "DELETE FROM OtherRows");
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
    static void IdentitySavepoint(string cs)
    {
        using var a = new SqlCeConnection(cs);
        using var b = new SqlCeConnection(cs);
        a.Open();
        b.Open();
        const string add = "INSERT INTO WaitingRows(V) VALUES(8)";
        using var x = a.BeginTransaction();
        Exec(a, x, "SAVEPOINT initial");
        Exec(a, x, add);
        CheckIndexTimeout(b, add);
        Check(LastId(b, null) == 26, "peer reservation after savepoint");
        Exec(a, x, add);
        Exec(a, x, "ROLLBACK TO initial");
        Exec(a, x, add);
        Check(LastId(a, x) == 29, "savepoint reclaimed peer reservation");
        x.Commit();
    }

    static void PackedInserts(string cs)
    {
        using var a = new SqlCeConnection(cs);
        using var b = new SqlCeConnection(cs);
        a.Open();
        b.Open();
        using (var tx = a.BeginTransaction())
        {
            using var insert = new SqlCeCommand("INSERT INTO OtherRows VALUES(@id,@v)", a, tx);
            var id = insert.Parameters.Add("@id", SqlDbType.Int);
            var value = insert.Parameters.Add("@v", SqlDbType.Int);
            for (int i = 1; i <= 9000; i++)
            {
                id.Value = i;
                value.Value = i * 2;
                insert.ExecuteNonQuery();
            }
            Exec(b, null, "UPDATE T SET V=71 WHERE Id=1");
            Check(Read(a, tx, 1) == 71, "packed rebase missed peer");
            Exec(a, tx, "SAVEPOINT packed");
            Exec(a, tx, "INSERT INTO OtherRows VALUES(9001,1)");
            Exec(b, null, "UPDATE T SET V=72 WHERE Id=1");
            Check(Read(a, tx, 1) == 72, "pending insert missed peer");
            Exec(a, tx, "ROLLBACK TO packed");
            Exec(a, tx, "UPDATE OtherRows SET V=99 WHERE Id=1");
            Exec(b, null, "UPDATE T SET V=73 WHERE Id=1");
            tx.Commit(CommitMode.Immediate);
        }
    }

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

    static void CheckIndexTimeout(SqlCeConnection db, string sql)
    {
        try { Exec(db, null, sql); throw new Exception("Missing index conflict for " + sql); }
        catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "index timeout"); }
    }

    static long LastId(SqlCeConnection db, SqlCeTransaction tx)
    {
        using (var q = new SqlCeCommand("SELECT @@IDENTITY", db, tx)) return Convert.ToInt64(q.ExecuteScalar());
    }

    static void ParallelIdentity(string cs)
    {
        const string add = "INSERT INTO SerialRows(V) VALUES(8)";
        const string down = "INSERT INTO DownRows(V) VALUES(7)";
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE SerialRows(Id int IDENTITY(1,1) PRIMARY KEY,V int)");
            Exec(a, null, "CREATE TABLE DownRows(Id bigint IDENTITY(5000000000,-2) PRIMARY KEY,V int)");
            Exec(a, null, add);
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE SerialRows SET V=9 WHERE Id=1");
                Exec(b, y, add);
                Check(LastId(b, y) == 2, "staged identity");
                x.Commit();
                y.Rollback();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, add);
                Exec(b, y, down);
                Check(LastId(a, x) == 3 && LastId(b, y) == 5000000000L, "independent identities");
                x.Commit();
                y.Commit();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, add);
                Check(LastId(a, x) == 4, "first reservation");
                try { Exec(b, y, add); throw new Exception("Expected identity timeout."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "identity timeout"); }
                Check(LastId(b, y) == 5, "timeout did not consume identity");
                Exec(a, x, add);
                Check(LastId(a, x) == 6, "timed out identity reused");
                y.Rollback();
                x.Commit(CommitMode.Immediate);
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, add);
                CheckIndexTimeout(b, add);
                Check(LastId(b, null) == 8, "timed out autocommit");
                x.Rollback();
            }
        }
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            Exec(db, null, add);
            Check(LastId(db, null) == 9, "reservation lost on reopen");
            Exec(db, null, down);
            Check(LastId(db, null) == 4999999998L, "descending reservation lost");
            VerifyIdentityRows(db);
        }
    }

    static void WaitingIdentity(string cs)
    {
        const string add = "INSERT INTO WaitingRows(V) VALUES(8)";
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        using (var started = new System.Threading.ManualResetEventSlim())
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE WaitingRows(Id int IDENTITY(11,3) PRIMARY KEY,V int)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, add);
                long assigned = 0;
#if NET
                Exception? failure = null;
#else
                Exception failure = null;
#endif
                var worker = new System.Threading.Thread(() =>
                {
                    started.Set();
                    try { Exec(b, null, add); assigned = LastId(b, null); }
                    catch (Exception ex) { failure = ex; }
                });
                worker.Start();
                started.Wait();
                bool completed = worker.Join(150);
                Exec(a, x, add);
                long second = LastId(a, x);
                x.Commit();
                worker.Join();
                Check(!completed && failure == null, "insert did not wait: " + failure);
                Check(assigned == 14 && second == 17, "waiting identity " + assigned + " / " + second);
                Exec(a, null, add);
                Check(LastId(a, null) == 20, "waiting identity advanced twice");
            }
        }
    }

    static void VerifyIdentityRows(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT Id,V FROM SerialRows ORDER BY Id", db))
        using (var r = q.ExecuteReader())
        {
            foreach (int id in new[] { 1, 3, 4, 6, 9 })
                Check(r.Read() && r.GetInt32(0) == id && r.GetInt32(1) == (id == 1 ? 9 : 8), "identity row");
            Check(!r.Read(), "unexpected identity row");
        }
    }

    static void ForeignKeys(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Parents(Id int PRIMARY KEY,V int)");
            Exec(a, null, "CREATE TABLE Children(Id int PRIMARY KEY,Pid int,V int," +
                "CONSTRAINT Link FOREIGN KEY(Pid) REFERENCES Parents(Id) ON UPDATE CASCADE ON DELETE CASCADE)");
            Exec(a, null, "INSERT INTO Parents VALUES(1,1)");
            Exec(a, null, "INSERT INTO Parents VALUES(2,2)");
            Exec(a, null, "INSERT INTO Children VALUES(1,1,1)");
            Exec(a, null, "INSERT INTO Children VALUES(2,2,2)");
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE Parents SET V=9 WHERE Id=1");
                Exec(b, y, "UPDATE Parents SET V=8 WHERE Id=2");
                Exec(a, x, "UPDATE Children SET V=7 WHERE Id=1");
                Exec(b, y, "UPDATE Children SET V=6 WHERE Id=2");
                y.Commit();
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Children SET Pid=2 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Parents SET V=99 WHERE Id=2");
                Exec(b, null, "UPDATE Parents SET V=10 WHERE Id=1");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Parents SET V=11 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Children SET Pid=1 WHERE Id=2");
                Exec(b, null, "INSERT INTO Children VALUES(3,2,5)");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "INSERT INTO Children VALUES(4,1,4)");
                CheckIndexTimeout(b, "UPDATE Parents SET V=99 WHERE Id=1");
                Exec(b, null, "UPDATE Parents SET V=12 WHERE Id=2");
                x.Commit();
            }
            try { Exec(a, null, "UPDATE Children SET Pid=99 WHERE Id=2"); throw new Exception("Missing parent accepted."); }
            catch (SqlCeException ex) { Check(ex.NativeError == 25026, "foreign key validation"); }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Children SET Pid=1 WHERE Id=3");
                CheckIndexTimeout(b, "UPDATE Parents SET V=99 WHERE Id=1");
                x.Rollback();
            }
            Exec(b, null, "UPDATE Parents SET V=11 WHERE Id=1");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Children SET Pid=NULL WHERE Id=2");
                Exec(b, null, "UPDATE Parents SET V=12 WHERE Id=2");
                x.Rollback();
            }
            Exec(a, null, "UPDATE Parents SET Id=20 WHERE Id=2");
            VerifyForeignKeys(b);
        }
    }

    static void VerifyForeignKeys(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT c.Id,c.Pid,c.V,p.V FROM Children c INNER JOIN Parents p ON c.Pid=p.Id ORDER BY c.Id", db))
        using (var r = q.ExecuteReader())
        {
            for (int i = 1; i <= 4; i++)
                Check(r.Read() && r.GetInt32(0) == i && r.GetInt32(1) == (i == 4 ? 1 : 20) &&
                    r.GetInt32(2) == 8 - i && r.GetInt32(3) == (i == 4 ? 11 : 12), "merged foreign keys");
            Check(!r.Read(), "unexpected child row");
        }
    }

    static void ReferenceDefaults(string cs, bool useDefault)
    {
        string parent = useDefault ? "DefaultOwners" : "NullOwners";
        string child = useDefault ? "DefaultParts" : "NullParts";
        string action = useDefault ? "SET DEFAULT" : "SET NULL";
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE " + parent + "(Id int PRIMARY KEY)");
            Exec(a, null, "CREATE TABLE " + child + "(Id int PRIMARY KEY, V int, OwnerId int " +
                (useDefault ? "DEFAULT 3 " : "") + "REFERENCES " + parent + "(Id) ON UPDATE " + action + " ON DELETE " + action + ")");
            for (int i = 1; i <= 3; i++)
            {
                Exec(a, null, "INSERT " + parent + " VALUES(" + i + ")");
                Exec(a, null, "INSERT " + child + " VALUES(" + i + ",0," + i + ")");
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM " + parent + " WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE " + child + " SET V=99 WHERE Id=1");
                Exec(b, null, "UPDATE " + child + " SET V=1 WHERE Id=2");
                x.Rollback();
            }
            using (var read = new SqlCeCommand("SELECT OwnerId FROM " + child + " WHERE Id=1", b))
                Check(Convert.ToInt32(read.ExecuteScalar()) == 1, "rollback " + action);
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE " + parent + " SET Id=9 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE " + child + " SET V=99 WHERE Id=1");
                Exec(b, null, "UPDATE " + child + " SET V=V+1 WHERE Id=2");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM " + parent + " WHERE Id=2");
                CheckIndexTimeout(b, "UPDATE " + child + " SET V=99 WHERE Id=2");
                Exec(b, y, "UPDATE " + child + " SET V=3 WHERE Id=3");
                x.Commit();
                y.Commit();
            }
            VerifyReferenceDefaults(b, useDefault);
        }
    }

    static void VerifyReferenceDefaults(SqlCeConnection db, bool useDefault)
    {
        string child = useDefault ? "DefaultParts" : "NullParts";
        using (var q = new SqlCeCommand("SELECT Id,V,OwnerId FROM " + child + " ORDER BY Id", db))
        using (var rows = q.ExecuteReader())
        {
            for (int i = 1; i <= 3; i++)
                Check(rows.Read() && rows.GetInt32(0) == i && rows.GetInt32(1) == (i == 1 ? 0 : i) &&
                    (useDefault || i == 3 ? rows.GetInt32(2) == 3 : rows.IsDBNull(2)), child + " row " + i);
            Check(!rows.Read(), "extra " + child);
        }
    }

    static void NestedCascades(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Roots(Id int PRIMARY KEY)");
            Exec(a, null, "CREATE TABLE Branches(Id int DEFAULT 0 PRIMARY KEY REFERENCES Roots(Id) ON DELETE SET DEFAULT ON UPDATE CASCADE)");
            Exec(a, null, "CREATE TABLE Leaves(Id int PRIMARY KEY, BranchId int REFERENCES Branches(Id) ON UPDATE CASCADE ON DELETE CASCADE,V int)");
            Exec(a, null, "INSERT Roots VALUES(0)");
            Exec(a, null, "INSERT Roots VALUES(1)");
            Exec(a, null, "INSERT Roots VALUES(2)");
            Exec(a, null, "INSERT Branches VALUES(1)");
            Exec(a, null, "INSERT Branches VALUES(2)");
            Exec(a, null, "INSERT Leaves VALUES(1,1,1)");
            Exec(a, null, "INSERT Leaves VALUES(2,2,2)");
            Exec(a, null, "INSERT Leaves VALUES(3,1,3)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Roots SET Id=9 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Leaves SET V=99 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Leaves SET BranchId=9 WHERE Id=2");
                Exec(b, null, "UPDATE Leaves SET V=20 WHERE Id=2");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM Roots WHERE Id=9");
                CheckIndexTimeout(b, "UPDATE Leaves SET V=99 WHERE Id=3");
                Exec(b, null, "UPDATE Leaves SET V=V+1 WHERE Id=2");
                x.Rollback();
            }
            using (var q = new SqlCeCommand("SELECT BranchId FROM Leaves WHERE Id=3", b))
                Check(Convert.ToInt32(q.ExecuteScalar()) == 9, "nested rollback");
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM Roots WHERE Id=9");
                Exec(b, y, "UPDATE Leaves SET V=V+1 WHERE Id=2");
                x.Commit();
                y.Commit();
            }
            VerifyNestedCascades(b);
        }
    }

    static void VerifyNestedCascades(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT l.Id,l.V,b.Id FROM Leaves l INNER JOIN Branches b ON b.Id=l.BranchId " +
            "INNER JOIN Roots r ON r.Id=b.Id ORDER BY l.Id", db))
        using (var rows = q.ExecuteReader())
        {
            for (int i = 1; i <= 3; i++)
                Check(rows.Read() && rows.GetInt32(0) == i && rows.GetInt32(1) == (i == 2 ? 22 : i) &&
                    rows.GetInt32(2) == (i == 2 ? 2 : 0), "nested cascade row " + i);
            Check(!rows.Read(), "extra nested cascade row");
        }
    }

    static void IndependentReferences(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Teams(Id int PRIMARY KEY, V int)");
            Exec(a, null, "CREATE TABLE WorkSites(Id int PRIMARY KEY, V int)");
            Exec(a, null, "CREATE TABLE Assignments(Id int PRIMARY KEY, TeamId int REFERENCES Teams(Id) ON UPDATE CASCADE ON DELETE SET NULL, SiteId int REFERENCES WorkSites(Id), V int)");
            Exec(a, null, "INSERT Teams(Id) VALUES(1)");
            Exec(a, null, "INSERT Teams(Id) VALUES(2)");
            Exec(a, null, "INSERT WorkSites(Id) VALUES(3)");
            Exec(a, null, "INSERT WorkSites(Id) VALUES(4)");
            Exec(a, null, "INSERT Assignments VALUES(1,1,3,10)");
            Exec(a, null, "INSERT Assignments VALUES(2,2,3,20)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Teams SET Id=9 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Assignments SET SiteId=4 WHERE Id=1");
                Exec(b, null, "UPDATE Assignments SET SiteId=4 WHERE Id=2");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM Teams WHERE Id=9");
                Exec(b, y, "UPDATE Assignments SET V=21 WHERE Id=2");
                x.Commit();
                y.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Teams SET Id=8 WHERE Id=2");
                Exec(b, null, "UPDATE Assignments SET V=11 WHERE Id=1");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Assignments SET V=12, TeamId=2, SiteId=4 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Teams SET V=99 WHERE Id=2");
                CheckIndexTimeout(b, "UPDATE WorkSites SET V=99 WHERE Id=4");
                Exec(b, null, "UPDATE WorkSites SET V=1 WHERE Id=3");
                x.Rollback();
            }
            using (var c = new SqlCeCommand("SELECT V FROM WorkSites WHERE Id=3", b))
                Check(Convert.ToInt32(c.ExecuteScalar()) == 1, "original site update lost");
            VerifyIndependentReferences(b);
        }
    }

    static void VerifyIndependentReferences(SqlCeConnection db)
    {
        using (var c = new SqlCeCommand("SELECT COUNT(*) FROM Assignments WHERE (Id=1 AND TeamId IS NULL AND SiteId=3 AND V=11) OR (Id=2 AND TeamId=2 AND SiteId=4 AND V=21)", db))
            Check(Convert.ToInt32(c.ExecuteScalar()) == 2, "independent references lost");
    }

    static void CompositeCascades(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Hubs(Area nvarchar(10) NOT NULL, N int NOT NULL, PRIMARY KEY(Area,N))");
            Exec(a, null, "CREATE TABLE Spokes(Id int PRIMARY KEY, Area nvarchar(10), N int, V int, " +
                "FOREIGN KEY(Area,N) REFERENCES Hubs(Area,N) ON UPDATE CASCADE ON DELETE CASCADE)");
            Exec(a, null, "CREATE TABLE Logs(Id int PRIMARY KEY, V int)");
            Exec(a, null, "INSERT Logs VALUES(1,0)");
            Exec(a, null, "INSERT Hubs VALUES('North',1)");
            Exec(a, null, "INSERT Hubs VALUES('North',2)");
            Exec(a, null, "INSERT Hubs VALUES('South',1)");
            Exec(a, null, "INSERT Spokes VALUES(1,'North',1,10)");
            Exec(a, null, "INSERT Spokes VALUES(2,'North',2,20)");
            Exec(a, null, "INSERT Spokes VALUES(3,'South',1,30)");
            Exec(a, null, "INSERT Spokes VALUES(4,'North',NULL,40)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Hubs SET N=9 WHERE Area='North' AND N=1");
                CheckIndexTimeout(b, "UPDATE Spokes SET V=99 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Spokes SET N=9 WHERE Id=4");
                CheckIndexTimeout(b, "UPDATE Spokes SET N=2 WHERE Id=4");
                Exec(b, null, "UPDATE Spokes SET V=21 WHERE Id=2");
                Exec(b, null, "UPDATE Spokes SET V=31 WHERE Id=3");
                Exec(b, null, "UPDATE Spokes SET V=41 WHERE Id=4");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE Hubs SET Area='West' WHERE N=9 AND Area='North'");
                CheckIndexTimeout(b, "UPDATE Spokes SET V=99 WHERE Id=1");
                Exec(b, y, "UPDATE Spokes SET V=22 WHERE Id=2");
                x.Commit();
                y.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM Hubs WHERE Area='West' AND N=9");
                CheckIndexTimeout(b, "UPDATE Spokes SET V=99 WHERE Id=2");
                Exec(b, null, "UPDATE Logs SET V=V+1 WHERE Id=1");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Hubs SET Area='East', N=3 WHERE Area='West' AND N=9");
                CheckIndexTimeout(b, "UPDATE Spokes SET V=99, Area='East', N=3 WHERE Id=2");
                CheckIndexTimeout(b, "UPDATE Spokes SET V=99 WHERE Id=1");
                Exec(b, null, "UPDATE Spokes SET V=V+1 WHERE Id=2");
                x.Rollback();
            }
            using (var c = new SqlCeCommand("SELECT COUNT(*) FROM Hubs h INNER JOIN Spokes s ON h.Area=s.Area AND h.N=s.N " +
                "WHERE s.Id=1 AND h.Area='West' AND h.N=9", b))
                Check(Convert.ToInt32(c.ExecuteScalar()) == 1, "two-column cascade rollback");
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE Hubs SET N=3, Area='East' WHERE N=9 AND Area='West'");
                CheckIndexTimeout(b, "UPDATE Spokes SET V=99 WHERE Id=1");
                Exec(b, y, "UPDATE Spokes SET V=V+1 WHERE Id=2");
                y.Commit();
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Spokes SET V=V+1, Area='East', N=3 WHERE Id=2");
                Exec(b, null, "UPDATE Spokes SET V=V+1 WHERE Id=4");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM Hubs WHERE Area='South' AND N=1");
                CheckIndexTimeout(b, "UPDATE Spokes SET V=99 WHERE Id=4");
                Exec(b, null, "UPDATE Logs SET V=V+1 WHERE Id=1");
                x.Commit();
            }
            VerifyCompositeCascades(b);
        }
    }

    static void VerifyCompositeCascades(SqlCeConnection db)
    {
        using (var c = new SqlCeCommand("SELECT Id,Area,N,V FROM Spokes ORDER BY Id", db))
        using (var r = c.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 1 && r.GetString(1) == "East" && r.GetInt32(2) == 3 && r.GetInt32(3) == 10, "two-column cascade commit");
            Check(r.Read() && r.GetInt32(0) == 2 && r.GetString(1) == "East" && r.GetInt32(2) == 3 && r.GetInt32(3) == 25, "composite peer update");
            Check(r.Read() && r.GetInt32(0) == 4 && r.GetString(1) == "North" && r.IsDBNull(2) && r.GetInt32(3) == 42, "partial NULL reference");
            Check(!r.Read(), "extra composite child");
        }
        using (var c = new SqlCeCommand("SELECT V FROM Logs WHERE Id=1", db))
            Check(Convert.ToInt32(c.ExecuteScalar()) == 2, "composite cascade lost unrelated edit");
    }

    static void CascadeWrites(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Owners(Id int PRIMARY KEY, V int)");
            Exec(a, null, "CREATE TABLE Parts(Id int PRIMARY KEY, OwnerId int REFERENCES Owners(Id) ON UPDATE CASCADE ON DELETE CASCADE, V int)");
            Exec(a, null, "CREATE TABLE Notes(Id int PRIMARY KEY, V int)");
            Exec(a, null, "INSERT Notes VALUES(1,0)");
            Exec(a, null, "INSERT Owners VALUES(1,1)");
            Exec(a, null, "INSERT Owners VALUES(2,2)");
            Exec(a, null, "INSERT Parts VALUES(1,1,1)");
            Exec(a, null, "INSERT Parts VALUES(2,2,2)");
            Exec(a, null, "INSERT Parts VALUES(3,1,3)");
            Exec(a, null, "INSERT Parts VALUES(4,NULL,4)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Owners SET Id=9 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Parts SET V=99 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Parts SET V=99 WHERE Id=3");
                CheckIndexTimeout(b, "UPDATE Owners SET V=99 WHERE Id=2");
                CheckIndexTimeout(b, "UPDATE Parts SET OwnerId=2 WHERE Id=4");
                CheckIndexTimeout(b, "UPDATE Parts SET OwnerId=9 WHERE Id=4");
                CheckIndexTimeout(b, "INSERT Parts VALUES(6,1,6)");
                Exec(b, null, "INSERT Parts VALUES(6,NULL,6)");
                Exec(b, null, "DELETE FROM Parts WHERE Id=6");
                Exec(b, null, "UPDATE Parts SET V=20 WHERE Id=2");
                Exec(b, null, "UPDATE Notes SET V=1 WHERE Id=1");
                x.Commit(CommitMode.Immediate);
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE Owners SET Id=10 WHERE Id=9");
                Exec(b, y, "UPDATE Parts SET V=21 WHERE Id=2");
                x.Commit();
                y.Commit();
            }
            using (var q = new SqlCeCommand("SELECT V FROM Parts WHERE Id=2", b))
                Check(Convert.ToInt32(q.ExecuteScalar()) == 21, "peer update lost after cascade");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM Owners WHERE Id=10");
                CheckIndexTimeout(b, "UPDATE Parts SET V=99 WHERE Id=2");
                Exec(b, null, "UPDATE Notes SET V=2 WHERE Id=1");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM Owners WHERE Id=2");
                Exec(b, null, "UPDATE Notes SET V=3 WHERE Id=1");
                x.Commit();
            }
            VerifyCascades(b);
        }
    }

    static void CascadeWait(string cs, bool oldKey, bool composite = false)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        using (var started = new System.Threading.ManualResetEventSlim())
        {
            a.Open();
            b.Open();
            using (var x = a.BeginTransaction())
            {
                string move = oldKey ? "UPDATE Owners SET Id=10 WHERE Id=11" : "UPDATE Owners SET Id=11 WHERE Id=10";
                string reference = oldKey ? "UPDATE Parts SET OwnerId=11 WHERE Id=4" : "INSERT Parts VALUES(7,11,7)";
                if (composite)
                {
                    move = oldKey ? "UPDATE Hubs SET N=2 WHERE Area='NORTH' AND N=8"
                                  : "UPDATE Hubs SET N=8 WHERE Area='NORTH' AND N=2";
                    reference = oldKey ? "UPDATE Spokes SET N=8 WHERE Id=4" : "INSERT Spokes VALUES(7,'North',8,7)";
                }
                Exec(a, x, move);
#if NET
                Exception? failure = null;
#else
                Exception failure = null;
#endif
                var worker = new System.Threading.Thread(() =>
                {
                    try
                    {
                        using (var y = b.BeginTransaction())
                        {
                            started.Set();
                            Exec(b, y, reference);
                            y.Commit();
                        }
                    }
                    catch (Exception ex) { failure = ex; started.Set(); }
                });
                worker.Start();
                started.Wait();
                bool completed = worker.Join(75);
                x.Commit(CommitMode.Immediate);
                worker.Join();
                Check(!completed, "child did not wait for moving parent");
                if (oldKey)
                    Check(failure is SqlCeException && ((SqlCeException)failure).NativeError == 25026, "retired key accepted " + failure);
                else Check(failure == null, "new key rejected " + failure);
            }
            if (oldKey && composite)
            {
                using (var q = new SqlCeCommand("SELECT N FROM Spokes WHERE Id=7", b))
                    Check(Convert.ToInt32(q.ExecuteScalar()) == 2, "new composite reference did not follow next cascade");
                Exec(b, null, "DELETE FROM Spokes WHERE Id=7");
                VerifyCompositeCascades(b);
            }
            else if (oldKey)
            {
                using (var q = new SqlCeCommand("SELECT OwnerId FROM Parts WHERE Id=7", b))
                    Check(Convert.ToInt32(q.ExecuteScalar()) == 10, "new reference did not follow next cascade");
                Exec(b, null, "DELETE FROM Parts WHERE Id=7");
            }
        }
    }

    static void VerifyCascades(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT Id,OwnerId,V FROM Parts ORDER BY Id", db))
        using (var rows = q.ExecuteReader())
        {
            foreach (int i in new int[] { 1, 3, 4 })
                Check(rows.Read() && rows.GetInt32(0) == i && rows.GetInt32(2) == i &&
                    (i == 4 ? rows.IsDBNull(1) : rows.GetInt32(1) == 10), "cascade row " + i);
            Check(!rows.Read(), "extra cascade row");
        }
        using (var q = new SqlCeCommand("SELECT V FROM Notes WHERE Id=1", db))
            Check(Convert.ToInt32(q.ExecuteScalar()) == 3, "independent write during cascade");
    }

    static void CompositePrimary(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Codes(Area nvarchar(12), N int, V int, PRIMARY KEY(Area,N))");
            Exec(a, null, "CREATE TABLE Entries(Id int PRIMARY KEY, Area nvarchar(12), N int, " +
                "FOREIGN KEY(Area,N) REFERENCES Codes(Area,N))");
            Exec(a, null, "INSERT INTO Codes VALUES('North',1,10)");
            Exec(a, null, "INSERT INTO Codes VALUES('North',2,20)");
            Exec(a, null, "INSERT INTO Entries VALUES(1,'North',1)");
            Exec(a, null, "INSERT INTO Entries VALUES(2,'North',1)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Entries SET N=2 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Codes SET V=99 WHERE Area='NORTH' AND N=2");
                CheckIndexTimeout(b, "UPDATE Codes SET V=99 WHERE Area='North'");
                CheckIndexTimeout(b, "UPDATE Codes SET V=99 WHERE Area='North' AND N=1 OR N=2");
                Exec(b, null, "UPDATE Codes SET V=11 WHERE Area='North' AND N=1");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                using (var update = new SqlCeCommand("UPDATE Codes SET V=V+2 WHERE N=@n AND Area=@area", a, x))
                {
                    update.Parameters.Add("@n", SqlDbType.Int).Value = 2;
                    update.Parameters.Add("@area", SqlDbType.NVarChar, 5).Value = "north-east";
                    Check(update.ExecuteNonQuery() == 1, "parameterized composite update");
                    update.Parameters["@n"].Value = 1;
                }
                CheckIndexTimeout(b, "UPDATE Entries SET N=2 WHERE Id=2");
                Exec(b, null, "UPDATE Codes SET V=12 WHERE Area='North' AND N=1");
                x.Commit();
            }
            using (var x = a.BeginTransaction(IsolationLevel.RepeatableRead))
            {
                using (var q = new SqlCeCommand("SELECT V FROM Codes WHERE Area='North' AND N=1", a, x))
                    Check(Convert.ToInt32(q.ExecuteScalar()) == 12, "composite repeatable read");
                CheckIndexTimeout(b, "UPDATE Codes SET V=99 WHERE N=1 AND Area='NORTH'");
                Exec(b, null, "UPDATE Codes SET V=23 WHERE Area='North' AND N=2");
                x.Commit();
            }
            using (var q = new SqlCeCommand("SELECT N,V FROM Codes ORDER BY N", b))
            using (var rows = q.ExecuteReader())
            {
                Check(rows.Read() && rows.GetInt32(0) == 1 && rows.GetInt32(1) == 12, "first composite parent");
                Check(rows.Read() && rows.GetInt32(0) == 2 && rows.GetInt32(1) == 23, "second composite parent");
                Check(!rows.Read(), "unexpected composite parent");
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE Entries SET N=2 WHERE Id=1");
                Exec(b, y, "UPDATE Entries SET N=2 WHERE Id=2");
                y.Commit();
                x.Commit();
            }
            try { Exec(a, null, "UPDATE Entries SET Area='South' WHERE Id=2"); throw new Exception("Invalid area."); }
            catch (SqlCeException ex) { Check(ex.NativeError == 25026, "composite primary validation"); }
            using (var q = new SqlCeCommand("SELECT COUNT(*) FROM Entries WHERE N=2 AND Area='North'", b))
                Check(Convert.ToInt32(q.ExecuteScalar()) == 2, "composite primary merge");
        }
    }

    static void TypedParentKey(string cs, bool guid)
    {
        string parent = guid ? "GuidParents" : "TextParents";
        string child = guid ? "GuidChildren" : "TextChildren";
        string type = guid ? "uniqueidentifier" : "nvarchar(20)";
        object first = guid ? (object)new Guid("6842c33b-0000-0000-0000-000000000001") : "O'Brien";
        object second = guid ? (object)new Guid("6842c33b-0000-0000-0000-000000000002") : "East";
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE " + parent + "(K " + type + " PRIMARY KEY, V int)");
            Exec(a, null, "CREATE TABLE " + child + "(Id int PRIMARY KEY, P " + type + " REFERENCES " + parent + "(K))");
            using (var insert = new SqlCeCommand("INSERT INTO " + parent + " VALUES(@key,0)", a))
            {
                insert.Parameters.AddWithValue("@key", first);
                insert.ExecuteNonQuery();
                insert.Parameters[0].Value = second;
                insert.ExecuteNonQuery();
            }
            using (var x = a.BeginTransaction())
            using (var insert = new SqlCeCommand("INSERT INTO " + child + " VALUES(1,@key)", a, x))
            using (var update = new SqlCeCommand("UPDATE " + parent + " SET V=V+1 WHERE K=@key", b))
            {
                insert.Parameters.AddWithValue("@key", first);
                insert.ExecuteNonQuery();
                update.Parameters.AddWithValue("@key", guid ? first : "O'BRIEN");
                try { update.ExecuteNonQuery(); throw new Exception("Missing typed parent conflict."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "typed parent timeout"); }
                update.Parameters[0].Value = second;
                Check(update.ExecuteNonQuery() == 1, "unrelated typed parent");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            using (var update = new SqlCeCommand("UPDATE " + parent + " SET V=10 WHERE K=@key", a, x))
            using (var peer = new SqlCeCommand("UPDATE " + parent + " SET V=V+1 WHERE K=@key", b))
            {
                update.Parameters.AddWithValue("@key", second);
                Check(update.ExecuteNonQuery() == 1, "typed parent update");
                if (guid) peer.Parameters.AddWithValue("@key", first);
                else peer.CommandText = "UPDATE TextParents SET V=V+1 WHERE K='O''Brien'";
                Check(peer.ExecuteNonQuery() == 1, "typed peer update");
                x.Commit();
            }
            using (var x = a.BeginTransaction(IsolationLevel.RepeatableRead))
            using (var read = new SqlCeCommand("SELECT V FROM " + parent + " WHERE K=@key", a, x))
            using (var write = new SqlCeCommand("UPDATE " + parent + " SET V=12 WHERE K=@key", b))
            {
                read.Parameters.AddWithValue("@key", first);
                Check(Convert.ToInt32(read.ExecuteScalar()) == 1, "typed repeatable read");
                write.Parameters.AddWithValue("@key", first);
                try { write.ExecuteNonQuery(); throw new Exception("Missing typed read conflict."); }
                catch (SqlCeLockTimeoutException ex) { Check(ex.NativeError == 25090, "typed read timeout"); }
                write.Parameters[0].Value = second;
                Check(write.ExecuteNonQuery() == 1, "typed unrelated write during read");
                Check(Convert.ToInt32(read.ExecuteScalar()) == 1, "typed repeatable value");
                x.Commit();
            }
            using (var q = new SqlCeCommand("SELECT V FROM " + parent + " WHERE K=@key", b))
            {
                q.Parameters.AddWithValue("@key", first);
                Check(Convert.ToInt32(q.ExecuteScalar()) == 1, "typed first parent");
                q.Parameters[0].Value = second;
                Check(Convert.ToInt32(q.ExecuteScalar()) == 12, "typed second parent");
            }
        }
    }

    static void AlternateParentKey(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Districts(RefNo int NOT NULL UNIQUE, V int, N bigint, Area nvarchar(12), PRIMARY KEY(Area,N))");
            Exec(a, null, "CREATE TABLE Offices(Id int PRIMARY KEY, RefNo int REFERENCES Districts(RefNo))");
            Exec(a, null, "INSERT INTO Districts VALUES(31,10,1,'West')");
            Exec(a, null, "INSERT INTO Districts VALUES(42,20,2,'West')");
            Exec(a, null, "INSERT INTO Offices VALUES(1,31)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Offices SET RefNo=42 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Districts SET V=99 WHERE Area='WEST' AND N=2");
                Exec(b, null, "UPDATE Districts SET V=11 WHERE N=1 AND Area='West'");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "INSERT INTO Offices VALUES(2,31)");
                CheckIndexTimeout(b, "UPDATE Districts SET V=99 WHERE Area='West' AND N=1");
                Exec(b, null, "UPDATE Districts SET V=21 WHERE Area='West' AND N=2");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Districts SET V=12 WHERE N=1 AND Area='West'");
                CheckIndexTimeout(b, "UPDATE Offices SET RefNo=31 WHERE Id=1");
                x.Commit();
            }
            using (var q = new SqlCeCommand("SELECT RefNo,V FROM Districts ORDER BY RefNo", b))
            using (var rows = q.ExecuteReader())
            {
                Check(rows.Read() && rows.GetInt32(0) == 31 && rows.GetInt32(1) == 12, "first alternate parent");
                Check(rows.Read() && rows.GetInt32(0) == 42 && rows.GetInt32(1) == 21, "second alternate parent");
                Check(!rows.Read(), "unexpected alternate parent");
            }
            using (var q = new SqlCeCommand("SELECT RefNo FROM Offices", b))
            using (var rows = q.ExecuteReader())
                Check(rows.Read() && rows.GetInt32(0) == 42 && !rows.Read(), "alternate child commit and rollback");
        }
    }

    static void CompositeAndSelfReferences(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE Regions(Id bigint PRIMARY KEY, Zone int, Code int, V int, UNIQUE(Zone,Code))");
            Exec(a, null, "CREATE TABLE Sites(Id int PRIMARY KEY, Z int, C int, V int," +
                "FOREIGN KEY(Z,C) REFERENCES Regions(Zone,Code) ON UPDATE CASCADE)");
            Exec(a, null, "INSERT INTO Regions VALUES(100,5,11,1)");
            Exec(a, null, "INSERT INTO Regions VALUES(200,5,12,2)");
            Exec(a, null, "INSERT INTO Sites VALUES(1,5,11,1)");
            Exec(a, null, "INSERT INTO Sites VALUES(2,5,12,2)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Sites SET C=12 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Regions SET V=99 WHERE Id=200");
                Exec(b, null, "UPDATE Regions SET V=3 WHERE Id=100");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Regions SET V=4 WHERE Id=100");
                CheckIndexTimeout(b, "UPDATE Sites SET C=11 WHERE Id=2");
                Exec(b, null, "UPDATE Sites SET Z=NULL WHERE Id=2");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "INSERT INTO Sites VALUES(3,5,11,3)");
                CheckIndexTimeout(b, "UPDATE Regions SET V=99 WHERE Id=100");
                Exec(b, null, "UPDATE Regions SET V=5 WHERE Id=200");
                x.Commit();
            }
            try { Exec(a, null, "UPDATE Sites SET Z=7 WHERE Id=1"); throw new Exception("Invalid composite key."); }
            catch (SqlCeException ex) { Check(ex.NativeError == 25026, "composite validation"); }
            Exec(a, null, "UPDATE Regions SET Code=13 WHERE Id=200");

            Exec(a, null, "CREATE TABLE Nodes(Id int PRIMARY KEY, ParentId int, V int, FOREIGN KEY(ParentId) REFERENCES Nodes(Id))");
            Exec(a, null, "INSERT INTO Nodes VALUES(1,NULL,1)");
            Exec(a, null, "INSERT INTO Nodes VALUES(2,NULL,2)");
            Exec(a, null, "INSERT INTO Nodes VALUES(3,NULL,3)");
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE Nodes SET ParentId=3 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE Nodes SET V=99 WHERE Id=3");
                Exec(b, y, "UPDATE Nodes SET ParentId=3 WHERE Id=2");
                x.Commit();
                y.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE Nodes SET ParentId=3 WHERE Id=3");
                Exec(b, null, "INSERT INTO Nodes VALUES(4,1,4)");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "INSERT INTO Nodes VALUES(5,5,5)");
                Exec(a, x, "INSERT INTO Nodes VALUES(6,5,6)");
                Exec(b, null, "UPDATE Regions SET V=6 WHERE Id=100");
                x.Commit();
            }
            try { Exec(a, null, "UPDATE Nodes SET ParentId=9 WHERE Id=2"); throw new Exception("Unknown node."); }
            catch (SqlCeException ex) { Check(ex.NativeError == 25026, "self reference validation"); }
            VerifyLinks(b);
        }
    }

    static void VerifyLinks(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT Id,Z,C FROM Sites ORDER BY Id", db))
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(1) == 5 && r.GetInt32(2) == 13, "composite cascade");
            Check(r.Read() && r.IsDBNull(1) && r.GetInt32(2) == 12, "partial NULL");
            Check(r.Read() && r.GetInt32(1) == 5 && r.GetInt32(2) == 11 && !r.Read(), "composite insert");
        }
        using (var q = new SqlCeCommand("SELECT Id,ParentId,V FROM Nodes ORDER BY Id", db))
        using (var r = q.ExecuteReader())
        {
            for (int i = 1; i <= 6; i++)
                Check(r.Read() && r.GetInt32(0) == i && r.GetInt32(1) == (i > 4 ? 5 : i == 4 ? 1 : 3) &&
                    r.GetInt32(2) == i, "node links");
            Check(!r.Read(), "unexpected node");
        }
    }

    static void IndexPages(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE PageKeys(Id int NOT NULL, V int NOT NULL)");
            using (var seed = a.BeginTransaction())
            using (var insert = new SqlCeCommand("INSERT PageKeys VALUES(@id,@v)", a, seed))
            {
                var id = insert.Parameters.Add("@id", SqlDbType.Int);
                var value = insert.Parameters.Add("@v", SqlDbType.Int);
                for (int i = 1; i <= 4096; i++)
                {
                    id.Value = i;
                    value.Value = 10 * i;
                    insert.ExecuteNonQuery();
                }
                seed.Commit();
            }
            // Build both indexes after loading so CE chooses a primary key seek.
            Exec(a, null, "ALTER TABLE PageKeys ADD CONSTRAINT PK_PageKeys PRIMARY KEY(Id)");
            Exec(a, null, "CREATE UNIQUE INDEX IX_PageKeys ON PageKeys(V)");
            b.Close();
            a.Close();
            a.Open();
            b.Open();
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE PageKeys SET V=101 WHERE Id=10");
                CheckIndexTimeout(b, "UPDATE PageKeys SET V=111 WHERE Id=11");
                CheckIndexTimeout(b, "UPDATE PageKeys SET V=102 WHERE Id=4001");
                Exec(b, null, "UPDATE PageKeys SET V=40001 WHERE Id=4000");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE PageKeys SET V=40002 WHERE Id=10");
                CheckIndexTimeout(b, "UPDATE PageKeys SET V=121 WHERE Id=12");
                CheckIndexTimeout(b, "UPDATE PageKeys SET V=40011 WHERE Id=4001");
                CheckIndexTimeout(b, "UPDATE PageKeys SET V=40002 WHERE Id=2100");
                Exec(b, null, "UPDATE PageKeys SET V=20001 WHERE Id=2000");
                x.Rollback();
            }
            using (var q = new SqlCeCommand("SELECT Id,V FROM PageKeys WHERE Id=10 OR Id=2000 ORDER BY Id", b))
            using (var rows = q.ExecuteReader())
            {
                Check(rows.Read() && rows.GetInt32(0) == 10 && rows.GetInt32(1) == 101, "restored source key");
                Check(rows.Read() && rows.GetInt32(0) == 2000 && rows.GetInt32(1) == 20001, "peer survived rollback");
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE PageKeys SET V=40003 WHERE Id=10");
                Exec(b, y, "UPDATE PageKeys SET V=20002 WHERE Id=2000");
                x.Commit();
                y.Commit();
            }
            VerifyPageKeys(b);
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM PageKeys WHERE Id=11");
                CheckIndexTimeout(b, "UPDATE PageKeys SET V=40101 WHERE Id=4010");
                CheckIndexTimeout(b, "DELETE FROM PageKeys WHERE Id=4010");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "INSERT INTO PageKeys VALUES(5000,50000)");
                CheckIndexTimeout(b, "UPDATE PageKeys SET V=111 WHERE Id=11");
                CheckIndexTimeout(b, "DELETE FROM PageKeys WHERE Id=11");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE PageKeys SET V=111 WHERE Id=11");
                CheckIndexTimeout(b, "DELETE FROM PageKeys WHERE Id=12");
                CheckIndexTimeout(b, "INSERT INTO PageKeys VALUES(5001,112)");
                Exec(b, null, "DELETE FROM PageKeys WHERE Id=4010");
                Exec(b, null, "INSERT INTO PageKeys VALUES(5001,50010)");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE PageKeys SET V=121 WHERE Id=12");
                Exec(b, y, "INSERT INTO PageKeys VALUES(5002,50020)");
                x.Commit();
                y.Commit();
            }
            VerifyPageChanges(b);
        }
    }

    static void VerifyPageChanges(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT Id,V FROM PageKeys WHERE Id IN (11,12,4010,5000,5001,5002) ORDER BY Id", db))
        using (var r = q.ExecuteReader())
        {
            foreach (int id in new int[] { 11, 12, 5001, 5002 })
                Check(r.Read() && r.GetInt32(0) == id && r.GetInt32(1) == 10 * id + (id < 100 ? 1 : 0), "page change " + id);
            Check(!r.Read(), "unexpected page changes");
        }
    }

    static void VerifyPageKeys(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("PageKeys", db))
        {
            q.CommandType = CommandType.TableDirect;
            q.IndexName = "IX_PageKeys";
            using (var r = q.ExecuteReader())
            {
                Check(r.Seek(DbSeekOptions.FirstEqual, 40003) && r.Read() && r.GetInt32(0) == 10, "moved key");
                Check(r.Seek(DbSeekOptions.FirstEqual, 20002) && r.Read() && r.GetInt32(0) == 2000, "middle key");
                Check(r.Seek(DbSeekOptions.FirstEqual, 40001) && r.Read() && r.GetInt32(0) == 4000, "distant key");
                foreach (int missing in new int[] { 100, 101, 20000, 20001, 40000, 40002 })
                    Check(!r.Seek(DbSeekOptions.FirstEqual, missing), "old or rolled back index key");
            }
        }
    }

    static void InsertAfterIndexWait(string cs, bool explicitTransaction)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        using (var started = new System.Threading.ManualResetEventSlim())
        {
            a.Open();
            b.Open();
            int prior = explicitTransaction ? 141 : 140;
            int id = explicitTransaction ? 5004 : 5003;
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE PageKeys SET V=V+1 WHERE Id=14");
#if NET
                Exception? failure = null;
#else
                Exception failure = null;
#endif
                var worker = new System.Threading.Thread(() =>
                {
                    try
                    {
                        using (var y = explicitTransaction ? b.BeginTransaction() : null)
                        {
                            started.Set();
                            using (var insert = new SqlCeCommand("INSERT INTO PageKeys VALUES(" + id + "," + prior + ")", b, y))
                                Check(insert.ExecuteNonQuery() == 1, "insert affected rows");
                            if (y != null) y.Commit();
                        }
                    }
                    catch (Exception ex) { failure = ex; started.Set(); }
                });
                worker.Start();
                started.Wait();
                bool completed = worker.Join(75);
                x.Commit(CommitMode.Immediate);
                worker.Join();
                Check(failure == null && !completed, "insert did not wait for released key " + failure);
            }
            using (var q = new SqlCeCommand("SELECT Id FROM PageKeys WHERE V=" + prior, b))
                Check(Convert.ToInt32(q.ExecuteScalar()) == id, "insert after key release");
        }
    }

    static void SecondaryIndexes(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, null, "CREATE TABLE MultiIndex(Id int PRIMARY KEY, X int, Y int, V int)");
            Exec(a, null, "CREATE UNIQUE INDEX IX_X ON MultiIndex(X)");
            Exec(a, null, "CREATE INDEX IX_Y ON MultiIndex(Y DESC,Id)");
            Exec(a, null, "INSERT INTO MultiIndex VALUES(1,1,1,1)");
            Exec(a, null, "INSERT INTO MultiIndex VALUES(2,2,2,2)");
            for (int i = 0; i < 2; i++)
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE MultiIndex SET X=X+10 WHERE Id=1");
                CheckIndexTimeout(b, "UPDATE MultiIndex SET X=12 WHERE Id=2");
                CheckIndexTimeout(b, "DELETE FROM MultiIndex WHERE Id=2");
                CheckIndexTimeout(b, "INSERT INTO MultiIndex VALUES(3,3,3,3)");
                Exec(b, y, "UPDATE MultiIndex SET Y=Y+10 WHERE Id=2");
                if (i == 0) { x.Commit(); y.Commit(); }
                else { y.Commit(); x.Commit(); }
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE MultiIndex SET X=X WHERE Id=1");
                Exec(b, null, "UPDATE MultiIndex SET X=42 WHERE Id=2");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE MultiIndex SET V=3 WHERE Id=1");
                Exec(b, null, "INSERT INTO MultiIndex VALUES(3,3,3,3)");
                x.Commit();
            }
            VerifyIndexes(a);
        }
    }

    static void UniqueAfterWait(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(new SqlCeConnectionStringBuilder(cs) { DefaultLockTimeout = 5000 }.ConnectionString))
        using (var started = new System.Threading.ManualResetEventSlim())
        {
            a.Open();
            b.Open();
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE MultiIndex SET X=77 WHERE Id=1");
#if NET
                Exception? failure = null;
#else
                Exception failure = null;
#endif
                var worker = new System.Threading.Thread(() =>
                {
                    started.Set();
                    try { Exec(b, null, "UPDATE MultiIndex SET X=77 WHERE Id=2"); }
                    catch (Exception ex) { failure = ex; }
                });
                worker.Start();
                started.Wait();
                bool completed = worker.Join(75);
                x.Commit();
                worker.Join();
                Check(!completed, "unique update did not wait");
                var duplicate = failure as SqlCeException;
                Check(duplicate != null && duplicate.NativeError == 25016, "unique conflict after wait: " + failure);
            }
            Exec(a, null, "UPDATE MultiIndex SET X=21 WHERE Id=1");
            VerifyIndexes(b);
        }
    }

    static void VerifyIndexes(SqlCeConnection db)
    {
        using (var q = new SqlCeCommand("SELECT Id,X,Y,V FROM MultiIndex ORDER BY Id", db))
        using (var r = q.ExecuteReader())
        {
            Check(r.Read() && r.GetInt32(0) == 1 && r.GetInt32(1) == 21 && r.GetInt32(2) == 1 && r.GetInt32(3) == 3, "unique index");
            Check(r.Read() && r.GetInt32(0) == 2 && r.GetInt32(1) == 42 && r.GetInt32(2) == 22 && r.GetInt32(3) == 2, "composite index");
            Check(r.Read() && r.GetInt32(0) == 3 && !r.Read(), "indexed insert");
        }
        using (var q = new SqlCeCommand("MultiIndex", db))
        {
            q.CommandType = CommandType.TableDirect;
            q.IndexName = "IX_X";
            using (var r = q.ExecuteReader())
            {
                Check(r.Seek(DbSeekOptions.FirstEqual, 21) && r.Read() && r.GetInt32(0) == 1, "unique seek");
                Check(!r.Seek(DbSeekOptions.FirstEqual, 1), "stale unique entry");
            }
            q.IndexName = "IX_Y";
            using (var r = q.ExecuteReader())
            {
                Check(r.Seek(DbSeekOptions.FirstEqual, 22, 2) && r.Read() && r.GetInt32(0) == 2, "composite seek");
                Check(!r.Seek(DbSeekOptions.FirstEqual, 2, 2), "stale composite entry");
            }
        }
    }

    public static void VerifyPacked(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) Check(engine.Verify(VerifyOption.Enhanced), "packed verify");
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            VerifyIdentityRows(db);
            VerifyScalarAssignments(db);
            VerifyForeignKeys(db);
            VerifyCascades(db);
            VerifyIndependentReferences(db);
            SharedForeignKeyTests.Verify(db);
            AlternateReferenceTests.Verify(db);
            PartialReferenceTests.Verify(db);
            AlternateOriginTests.Verify(db);
            MultiplePathTests.Verify(db);
            IndexedCascadeTests.Verify(db);
            UnchangedKeyTests.Verify(db);
            CascadeLeafTests.Verify(db);
            DefaultLeafTests.Verify(db);
            IndirectLeafTests.Verify(db);
            DuplicateLeafTests.Verify(db);
            VerifyCompositeCascades(db);
            VerifyReferenceDefaults(db, false);
            VerifyReferenceDefaults(db, true);
            VerifyNestedCascades(db);
            VerifyLinks(db);
            VerifyIndexes(db);
            VerifyPageKeys(db);
            VerifyPageChanges(db);
            using (var seek = new SqlCeCommand("PageKeys", db))
            {
                seek.CommandType = CommandType.TableDirect;
                seek.IndexName = "IX_PageKeys";
                using (var r = seek.ExecuteReader())
                {
                    Check(!r.Seek(DbSeekOptions.FirstEqual, 40100), "deleted secondary key");
                    Check(r.Seek(DbSeekOptions.FirstEqual, 140) && r.Read() && r.GetInt32(0) == 5003, "released key autocommit");
                    Check(r.Seek(DbSeekOptions.FirstEqual, 141) && r.Read() && r.GetInt32(0) == 5004, "released key transaction");
                    Check(r.Seek(DbSeekOptions.FirstEqual, 142) && r.Read() && r.GetInt32(0) == 14, "updated secondary key");
                }
            }
            Check(Read(db, null, 1) == 73, "packed commit lost peer");
            using (var q = new SqlCeCommand("SELECT Id,V FROM OtherRows ORDER BY Id", db))
            using (var rows = q.ExecuteReader())
            {
                for (int i = 1; i <= 9000; i++)
                    Check(rows.Read() && rows.GetInt32(0) == i && rows.GetInt32(1) == (i == 1 ? 99 : i * 2), "packed value");
                Check(!rows.Read(), "packed rollback");
            }
        }
    }

    public static void Run() { Run(""); }

    public static void Run(string export)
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
                Exec(db,null,"CREATE TABLE OtherRows (Id int PRIMARY KEY, V int)");
                Exec(db,null,"INSERT T VALUES (1,0)");
                Exec(db,null,"INSERT T VALUES (2,0)");
            }
            ParallelIdentity(cs);
            ScalarAssignments(cs);
            WaitingIdentity(new SqlCeConnectionStringBuilder(cs) { DefaultLockTimeout = 5000 }.ConnectionString);
            ForeignKeys(cs);
            CascadeWrites(cs);
            IndependentReferences(cs);
            SharedForeignKeyTests.Run(cs);
            AlternateReferenceTests.Run(cs);
            PartialReferenceTests.Run(cs);
            AlternateOriginTests.Run(cs);
            MultiplePathTests.Run(cs);
            IndexedCascadeTests.Run(cs);
            UnchangedKeyTests.Run(cs);
            CascadeLeafTests.Run(cs);
            DefaultLeafTests.Run(cs);
            IndirectLeafTests.Run(cs);
            DuplicateLeafTests.Run(cs);
            CompositeCascades(cs);
            ReferenceDefaults(cs, false);
            ReferenceDefaults(cs, true);
            NestedCascades(cs);
            string cascadeWait = new SqlCeConnectionStringBuilder(cs) { DefaultLockTimeout = 5000 }.ConnectionString;
            CascadeWait(cascadeWait, false);
            CascadeWait(cascadeWait, true);
            CascadeWait(cascadeWait, false, true);
            CascadeWait(cascadeWait, true, true);
            CompositeAndSelfReferences(cs);
            CompositePrimary(cs);
            AlternateParentKey(cs);
            TypedParentKey(cs, false);
            TypedParentKey(cs, true);
            SecondaryIndexes(cs);
            IndexPages(cs);
            string wait = new SqlCeConnectionStringBuilder(cs) { DefaultLockTimeout = 5000 }.ConnectionString;
            InsertAfterIndexWait(wait, false);
            InsertAfterIndexWait(wait, true);
            UniqueAfterWait(new SqlCeConnectionStringBuilder(cs) { DefaultLockTimeout = 5000 }.ConnectionString);
            Pair(cs,false);
            Pair(cs,true);
            Rollback(cs);
            InsertAfterUpdate(cs, false);
            InsertAfterUpdate(cs, true);
            DeleteAfterUpdate(cs, false);
            DeleteAfterUpdate(cs, true);
#if NET
            IdentitySavepoint(cs);
            SavepointsAndCommits(cs);
            PackedInserts(cs);
            VerifyPacked(path);
            if (export.Length != 0) File.Copy(path, export, true);
#endif
            using (var e = new SqlCeEngine(cs)) Check(e.Verify(VerifyOption.Enhanced), "verify");
        }
        finally { File.Delete(path); }
    }
}