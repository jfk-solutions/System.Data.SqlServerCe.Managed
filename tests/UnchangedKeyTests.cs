using System;
using System.Data.SqlServerCe;

public static class UnchangedKeyTests
{
    const string Same = "UPDATE StableParent SET RefNo=2 WHERE Id=102";

    static void Exec(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void Update(SqlCeConnection db, SqlCeTransaction tx, string sql)
    {
        using (var c = new SqlCeCommand(sql, db, tx))
        {
            if (sql.Contains("@p")) c.Parameters.AddWithValue("@p", 2);
            if (c.ExecuteNonQuery() != 1) throw new Exception("Expected one affected row for " + sql);
        }
    }

    static void Blocked(SqlCeConnection db, string sql)
    {
        try { Exec(db, sql); }
        catch (SqlCeLockTimeoutException ex)
        {
            if (ex.NativeError == 25090) return;
            throw;
        }
        throw new Exception("Expected lock timeout for " + sql);
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, "CREATE TABLE StableParent(Id int PRIMARY KEY, RefNo int NOT NULL UNIQUE, V int)");
            Exec(a, "CREATE TABLE StableChild(Id int PRIMARY KEY, K int, V int, " +
                "FOREIGN KEY(K) REFERENCES StableParent(RefNo) ON UPDATE CASCADE)");
            Exec(a, "INSERT StableParent VALUES(101,1,0)");
            Exec(a, "INSERT StableParent VALUES(102,2,0)");
            Exec(a, "INSERT StableChild VALUES(1,1,0)");
            Exec(a, "INSERT StableChild VALUES(2,2,0)");
            Exec(a, "INSERT StableChild VALUES(3,NULL,0)");

            string[] assignments = {
                "RefNo=2", "RefNo=@p", "RefNo=RefNo", "RefNo=(RefNo+1)-1",
                "RefNo=2,V=V+1", "V=V+1,RefNo=@p", "V=V+1,RefNo=RefNo", "V=V+1,RefNo=RefNo+0"
            };
            foreach (string assignment in assignments)
            foreach (bool reverse in new[] { false, true })
            {
                // Move the other key out and back once per assignment.
                string stable = "UPDATE StableParent SET " + assignment + " WHERE Id=102";
                string move = "UPDATE StableParent SET RefNo=" + (reverse ? "1" : "9") + " WHERE Id=101";
                foreach (string peer in new[] { move, "UPDATE StableChild SET V=V+1 WHERE Id=2",
                    "UPDATE StableChild SET V=V+1 WHERE Id=1" })
                using (var x = a.BeginTransaction())
                using (var y = b.BeginTransaction())
                {
                    Update(a, x, reverse ? stable : peer);
                    Update(b, y, reverse ? peer : stable);
                    x.Commit();
                    y.Commit();
                }
            }

            Exec(a, "CREATE INDEX IX_StableValue ON StableParent(V)");
            using (var x = a.BeginTransaction())
            {
                Update(a, x, "UPDATE StableParent SET RefNo=9 WHERE Id=101");
                Exec(b, "UPDATE StableParent SET RefNo=RefNo,V=V+1 WHERE Id=102");
                x.Rollback();
            }

            // The original parent row still requires a write lock, even
            // when the assigned key and all other stored bytes are unchanged.
            foreach (string conflict in new[] { "UPDATE StableParent SET V=99 WHERE Id=102",
                "UPDATE StableChild SET K=2 WHERE Id=3" })
            foreach (bool reverse in new[] { false, true })
            using (var x = a.BeginTransaction())
            {
                Update(a, x, reverse ? conflict : Same);
                Blocked(b, reverse ? Same : conflict);
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            {
                Update(a, x, Same);
                Exec(b, "UPDATE StableChild SET K=1 WHERE Id=3");
                x.Rollback();
            }
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        using (var c = new SqlCeCommand("SELECT Id,RefNo,V FROM StableParent ORDER BY Id", db))
        using (var r = c.ExecuteReader())
            if (!r.Read() || r.GetInt32(0) != 101 || r.GetInt32(1) != 1 || r.GetInt32(2) != 0 ||
                !r.Read() || r.GetInt32(0) != 102 || r.GetInt32(1) != 2 || r.GetInt32(2) != 25 || r.Read())
                throw new Exception("Unchanged parent key or concurrent update lost.");
        using (var c = new SqlCeCommand("SELECT Id,K,V FROM StableChild ORDER BY Id", db))
        using (var r = c.ExecuteReader())
            if (!r.Read() || r.GetInt32(0) != 1 || r.GetInt32(1) != 1 || r.GetInt32(2) != 16 ||
                !r.Read() || r.GetInt32(0) != 2 || r.GetInt32(1) != 2 || r.GetInt32(2) != 16 ||
                !r.Read() || r.GetInt32(0) != 3 || r.GetInt32(1) != 1 || r.GetInt32(2) != 0 || r.Read())
                throw new Exception("Unexpected child row after unchanged key update.");
    }
}
