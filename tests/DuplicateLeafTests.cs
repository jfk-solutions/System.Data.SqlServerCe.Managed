using System;
using System.Data;
using System.Data.SqlServerCe;

public static class DuplicateLeafTests
{
    const int Distinct = 4200;
    const int Extra = 1600;
    const string Move = "UPDATE RepeatParent SET Id=39001 WHERE Id=10000";

    static void Exec(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void Exec(SqlCeConnection db, SqlCeTransaction tx, string sql)
    {
        using (var c = new SqlCeCommand(sql, db, tx)) c.ExecuteNonQuery();
    }

    static void Blocked(SqlCeConnection db, string sql)
    {
        try { Exec(db, sql); }
        catch (SqlCeLockTimeoutException ex)
        {
            if (ex.NativeError == 25090) return;
            throw;
        }
        throw new Exception("Missing duplicate leaf conflict for " + sql);
    }

    static void Seed(SqlCeConnection db)
    {
        Exec(db, "CREATE TABLE RepeatParent(Id int NOT NULL)");
        Exec(db, "CREATE TABLE RepeatChild(Id int NOT NULL, K int, V int)");
        using (var tx = db.BeginTransaction())
        using (var parent = new SqlCeCommand("INSERT RepeatParent VALUES(@k)", db, tx))
        using (var child = new SqlCeCommand("INSERT RepeatChild VALUES(@i,@k,0)", db, tx))
        {
            var key = parent.Parameters.Add("@k", SqlDbType.Int);
            var id = child.Parameters.Add("@i", SqlDbType.Int);
            var reference = child.Parameters.Add("@k", SqlDbType.Int);
            for (int i = 1; i <= Distinct; i++)
            {
                key.Value = reference.Value = i * 10;
                id.Value = i;
                parent.ExecuteNonQuery();
                child.ExecuteNonQuery();
                if (i != 1000) continue;
                // This one key alone requires several secondary leaves.
                for (int j = 1; j <= Extra; j++)
                {
                    id.Value = Distinct + j;
                    child.ExecuteNonQuery();
                }
            }
            tx.Commit();
        }
        Exec(db, "ALTER TABLE RepeatParent ADD CONSTRAINT PK_RepeatParent PRIMARY KEY(Id)");
        Exec(db, "ALTER TABLE RepeatChild ADD CONSTRAINT PK_RepeatChild PRIMARY KEY(Id)");
        Exec(db, "CREATE INDEX IX_RepeatChild ON RepeatChild(K)");
        Exec(db, "ALTER TABLE RepeatChild ADD CONSTRAINT FK_RepeatParent FOREIGN KEY(K) REFERENCES RepeatParent(Id) ON UPDATE CASCADE");
    }

    public static void Run(string cs)
    {
        string high = new SqlCeConnectionStringBuilder(cs) { DefaultLockEscalation = 20000 }.ConnectionString;
        using (var a = new SqlCeConnection(high))
        using (var b = new SqlCeConnection(high))
        {
            a.Open();
            b.Open();
            Seed(a);
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, Move);
                foreach (int id in new[] { 1000, 4900, 5800 })
                    Blocked(b, "UPDATE RepeatChild SET V=99 WHERE Id=" + id);
                // Source neighbors, destination and a distant leaf all
                // conflict for index edits in this distribution.
                foreach (int id in new[] { 999, 1001, 3901, 2400 })
                    Blocked(b, "DELETE FROM RepeatChild WHERE Id=" + id);
                Blocked(b, "UPDATE RepeatChild SET K=NULL WHERE Id=2400");
                Blocked(b, "INSERT RepeatChild VALUES(6000,NULL,1)");
                Exec(b, "UPDATE RepeatChild SET V=1 WHERE Id=999");
                x.Rollback();
            }
            CheckIndex(b, 10000, 39001);
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, Move);
                Exec(b, y, "UPDATE RepeatChild SET V=2 WHERE Id=3901");
                Exec(b, y, "UPDATE RepeatChild SET V=3 WHERE Id=2400");
                y.Commit();
                x.Commit();
            }
            Verify(b);
        }
    }

    static void CheckIndex(SqlCeConnection db, int expected, int missing)
    {
        using (var c = new SqlCeCommand("RepeatChild", db))
        {
            c.CommandType = CommandType.TableDirect;
            c.IndexName = "IX_RepeatChild";
            using (var r = c.ExecuteReader())
            {
                if (r.Seek(DbSeekOptions.FirstEqual, missing) || !r.Seek(DbSeekOptions.FirstEqual, expected))
                    throw new Exception("Unexpected duplicate key after cascade.");
                int count = 0;
                while (r.Read() && r.GetInt32(1) == expected) count++;
                if (count != Extra + 1) throw new Exception("Unexpected duplicate key count " + count);
            }
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        CheckIndex(db, 39001, 10000);
        using (var c = new SqlCeCommand("SELECT Id,K,V FROM RepeatChild ORDER BY Id", db))
        using (var r = c.ExecuteReader())
        {
            for (int i = 1; i <= Distinct + Extra; i++)
            {
                int key = i == 1000 || i > Distinct ? 39001 : i * 10;
                int value = i == 999 ? 1 : i == 3901 ? 2 : i == 2400 ? 3 : 0;
                if (!r.Read() || r.GetInt32(0) != i || r.GetInt32(1) != key || r.GetInt32(2) != value)
                    throw new Exception("Incorrect child after duplicate cascade " + i);
            }
            if (r.Read()) throw new Exception("Unexpected child after duplicate cascade.");
        }
    }
}
