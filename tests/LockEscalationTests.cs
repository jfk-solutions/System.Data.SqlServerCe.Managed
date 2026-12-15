using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// Shared between the managed client and Microsoft CE 4.
public static class LockEscalationTests
{
    static void Check(bool success, string detail)
    {
        if (!success) throw new Exception("Lock escalation: " + detail);
    }

    static void Seed(SqlCeConnection db, string keyType)
    {
        using (var tx = db.BeginTransaction())
        using (var q = db.CreateCommand())
        {
            q.Transaction = tx;
            foreach (string name in new[] { "LockKeys", "OtherKeys" })
            {
                q.Parameters.Clear();
                q.CommandText = "CREATE TABLE " + name + " (Id " + keyType + " PRIMARY KEY, V int)";
                q.ExecuteNonQuery();
                q.CommandText = "INSERT INTO " + name + " VALUES (@id,0)";
                var id = q.Parameters.AddWithValue("@id", 1);
                for (int i = 1; i <= 160; i++) { id.Value = i; q.ExecuteNonQuery(); }
            }
            tx.Commit(CommitMode.Immediate);
        }
    }

    static void Peer(SqlCeConnection db, bool writer, bool blocked, bool insert = false)
    {
        using (var tx = db.BeginTransaction(IsolationLevel.RepeatableRead))
        using (var q = db.CreateCommand())
        {
            q.Transaction = tx;
            q.CommandText = writer ? "SELECT V FROM LockKeys WHERE Id=160" :
                insert ? "INSERT INTO LockKeys VALUES(161,0)" : "UPDATE LockKeys SET V=3 WHERE Id=160";
            try
            {
                if (writer) Check(q.ExecuteScalar() is int, "peer read");
                else Check(q.ExecuteNonQuery() == 1, "peer write");
                Check(!blocked, "disjoint key was not protected by a table lock");
            }
            catch (SqlCeLockTimeoutException ex)
            {
                string conflict = writer ? "is lock (x blocks)" : "ix lock (s blocks)";
                var p = ex.Errors[0].ErrorParameters;
                Check(blocked && ex.NativeError == 25090 && p[0] == "LockKeys" && p[1] == conflict &&
                    p[2] == "TAB", "unexpected timeout " + ex.Message);
            }
            tx.Rollback();
        }
    }

    static void Points(SqlCeConnection db, SqlCeConnection peer, int threshold, bool write, bool mixed)
    {
        using (var tx = db.BeginTransaction(IsolationLevel.RepeatableRead))
        using (var q = db.CreateCommand())
        {
            q.Transaction = tx;
            var id = q.Parameters.AddWithValue("@id", 1);
            const string read = "SELECT V FROM LockKeys WHERE Id=@id";
            const string update = "UPDATE LockKeys SET V=1 WHERE Id=@id";
            q.CommandText = "SELECT V FROM OtherKeys WHERE Id=@id";
            for (int i = 1; i <= 20; i++) { id.Value = i; q.ExecuteScalar(); }
            q.CommandText = write && !mixed ? update : read;
            for (int i = 1; i <= threshold; i++)
            {
                id.Value = i % 2 == 0 ? 1 : 1000 + i;
                if (write && !mixed) q.ExecuteNonQuery(); else q.ExecuteScalar();
            }
            Peer(peer, write, false);
            for (int i = 2; i <= threshold - 4; i++)
            {
                if (mixed && i == 21) q.CommandText = update;
                id.Value = i;
                if (write && (!mixed || i > 20)) Check(q.ExecuteNonQuery() == 1, "update");
                else Check(q.ExecuteScalar() is int, "read");
            }
            Peer(peer, write, false);
            id.Value = threshold - 3;
            if (write) q.ExecuteNonQuery(); else q.ExecuteScalar();
            Peer(peer, write, true);
            if (!write) Peer(peer, false, true, true);
            if (mixed) tx.Commit(); else tx.Rollback();
        }
        Peer(peer, write, false);
    }

    static void Scan(SqlCeConnection db, SqlCeConnection peer, int threshold)
    {
        using (var tx = db.BeginTransaction(IsolationLevel.RepeatableRead))
        using (var q = new SqlCeCommand("SELECT V FROM LockKeys", db, tx))
        {
            using (var r = q.ExecuteReader())
            {
                for (int i = 0; i < threshold - 3; i++) Check(r.Read(), "short scan");
                Peer(peer, false, false, true);
                Check(r.Read(), "scan threshold");
                Peer(peer, false, true, true);
            }
            tx.Rollback();
        }
        Peer(peer, false, false, true);
        using (var q = db.CreateCommand())
        {
            q.CommandText = "CREATE TABLE CountKeys (Id int PRIMARY KEY)";
            q.ExecuteNonQuery();
            q.CommandText = "INSERT CountKeys SELECT Id FROM LockKeys WHERE Id<" + (threshold - 3);
            q.ExecuteNonQuery();
            for (int i = 0; i < 2; i++)
            {
                if (i == 1)
                {
                    q.CommandText = "INSERT CountKeys VALUES (200)";
                    q.ExecuteNonQuery();
                }
                using (var tx = db.BeginTransaction(IsolationLevel.RepeatableRead))
                using (var count = new SqlCeCommand("SELECT COUNT(*) FROM CountKeys", db, tx))
                using (var other = peer.BeginTransaction())
                using (var add = new SqlCeCommand("INSERT CountKeys VALUES (300)", peer, other))
                {
                    Check(Equals(count.ExecuteScalar(), threshold - 4 + i), "count");
                    try { add.ExecuteNonQuery(); Check(i == 0, "missing aggregate lock"); }
                    catch (SqlCeLockTimeoutException ex) { Check(i == 1 && ex.NativeError == 25090, "count timeout"); }
                    other.Rollback();
                    tx.Rollback();
                }
            }
            q.CommandText = "DROP TABLE CountKeys";
            q.ExecuteNonQuery();
        }
    }

    static void Upgrade(SqlCeConnection db, SqlCeConnection peer)
    {
        using (var tx = db.BeginTransaction(IsolationLevel.RepeatableRead))
        using (var other = peer.BeginTransaction(IsolationLevel.RepeatableRead))
        using (var q = new SqlCeCommand("SELECT V FROM LockKeys WHERE Id=@id", db, tx))
        using (var read = new SqlCeCommand("SELECT V FROM LockKeys WHERE Id=159", peer, other))
        {
            read.ExecuteScalar();
            var id = q.Parameters.AddWithValue("@id", 1);
            for (int i = 1; i <= 47; i++) { id.Value = i; q.ExecuteScalar(); }
            id.Value = 48;
            q.CommandText = "UPDATE LockKeys SET V=3 WHERE Id=@id";
            try { q.ExecuteNonQuery(); throw new Exception("Premature lock upgrade."); }
            catch (SqlCeLockTimeoutException ex)
            {
                Check(ex.NativeError == 25090 && ex.Errors[0].ErrorParameters[1] == "x lock (is blocks)",
                    "upgrade conflict " + ex.Message);
            }
            other.Rollback();
            Check(q.ExecuteNonQuery() == 1, "retry lock upgrade");
            Peer(peer, true, true);
            tx.Rollback();
        }
    }

    static void Contended(SqlCeConnection db, SqlCeConnection peer)
    {
        using (var held = peer.BeginTransaction(IsolationLevel.RepeatableRead))
        using (var get = new SqlCeCommand("SELECT V FROM LockKeys WHERE Id=159", peer, held))
        using (var tx = db.BeginTransaction())
        using (var change = new SqlCeCommand("UPDATE LockKeys SET V=2 WHERE Id=@id", db, tx))
        {
            get.ExecuteScalar();
            var id = change.Parameters.AddWithValue("@id", 1);
            for (int i = 1; i <= 118; i++)
            {
                id.Value = i;
                Check(change.ExecuteNonQuery() == 1, "disjoint update");
                if (i == 52) held.Rollback();
                if (i == 53 || i == 117 || i == 118) Peer(peer, true, i == 118);
            }
            tx.Rollback();
        }
    }

    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Default Lock Timeout=40";
        try
        {
            foreach (int threshold in new[] { 50, 100 })
            using (var first = new SqlCeConnection(cs + (threshold == 50 ? ";Default Lock Escalation=50" : "")))
            using (var second = new SqlCeConnection(cs + ";SSCE:Default Lock Escalation=75"))
            {
                using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
                first.Open();
                second.Open();
                Seed(first, threshold == 50 ? "int" : "bigint");
                Scan(first, second, threshold);
                Points(second, first, threshold, false, false);
                Points(first, second, threshold, true, false);
                if (threshold == 50)
                {
                    Points(second, first, threshold, true, true);
                    Contended(first, second);
                    Upgrade(first, second);
                }
                second.Close();
                first.Close();
                File.Delete(path);
            }
        }
        finally { File.Delete(path); }
    }
}
