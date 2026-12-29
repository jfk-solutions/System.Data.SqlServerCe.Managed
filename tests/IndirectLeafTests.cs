using System;
using System.Data;
using System.Data.SqlServerCe;

public static class IndirectLeafTests
{
    static void Exec(SqlCeConnection db, string sql)
    {
        using (var command = new SqlCeCommand(sql, db)) command.ExecuteNonQuery();
    }

    static void Exec(SqlCeConnection db, SqlCeTransaction tx, string sql)
    {
        using (var c = new SqlCeCommand(sql, db, tx)) c.ExecuteNonQuery();
    }

    static void Seed(SqlCeConnection db)
    {
        Exec(db, "CREATE TABLE IndirectRoots(Id int NOT NULL)");
        Exec(db, "CREATE TABLE IndirectBranches(Id int DEFAULT 0 NOT NULL)");
        Exec(db, "CREATE TABLE IndirectLeaves(Id int NOT NULL, BranchId int NOT NULL)");
        Exec(db, "INSERT IndirectRoots VALUES(0)");
        using (var tx = db.BeginTransaction())
        using (var root = new SqlCeCommand("INSERT IndirectRoots VALUES(@k)", db, tx))
        using (var branch = new SqlCeCommand("INSERT IndirectBranches VALUES(@k)", db, tx))
        using (var leaf = new SqlCeCommand("INSERT IndirectLeaves VALUES(@i,@k)", db, tx))
        {
            var a = root.Parameters.Add("@k", SqlDbType.Int);
            var b = branch.Parameters.Add("@k", SqlDbType.Int);
            var c = leaf.Parameters.Add("@k", SqlDbType.Int);
            var id = leaf.Parameters.Add("@i", SqlDbType.Int);
            for (int i = 1; i <= 4200; i++)
            {
                a.Value = b.Value = c.Value = i * 10;
                id.Value = i;
                root.ExecuteNonQuery();
                branch.ExecuteNonQuery();
                leaf.ExecuteNonQuery();
            }
            tx.Commit();
        }
        Exec(db, "ALTER TABLE IndirectRoots ADD CONSTRAINT PK_IndirectRoots PRIMARY KEY(Id)");
        Exec(db, "ALTER TABLE IndirectBranches ADD CONSTRAINT PK_IndirectBranches PRIMARY KEY(Id)");
        Exec(db, "ALTER TABLE IndirectLeaves ADD CONSTRAINT PK_IndirectLeaves PRIMARY KEY(Id)");
        Exec(db, "CREATE INDEX IX_IndirectLeaves ON IndirectLeaves(BranchId)");
        Exec(db, "ALTER TABLE IndirectBranches ADD CONSTRAINT FK_IndirectRoots FOREIGN KEY(Id) " +
            "REFERENCES IndirectRoots(Id) ON DELETE SET DEFAULT ON UPDATE CASCADE");
        Exec(db, "ALTER TABLE IndirectLeaves ADD CONSTRAINT FK_IndirectBranches FOREIGN KEY(BranchId) " +
            "REFERENCES IndirectBranches(Id) ON UPDATE CASCADE ON DELETE CASCADE");
    }

    static void CheckOverlap(SqlCeConnection a, SqlCeConnection b, string change, bool reverse, int id, bool commit)
    {
        string remove = "DELETE FROM IndirectLeaves WHERE Id=" + id;
        using (var x = a.BeginTransaction())
        using (var y = b.BeginTransaction())
        {
            Exec(a, x, reverse ? remove : change);
            bool conflict = id == 11 || id == 4001;
            try { Exec(b, y, reverse ? change : remove); }
            catch (SqlCeLockTimeoutException ex)
            {
                if (conflict && ex.NativeError == 25090) return;
                throw;
            }
            if (conflict) throw new Exception("Missing indirect cascade conflict for " + id + " and " + change);
            if (commit)
            {
                y.Commit();
                x.Commit();
            }
            else
            {
                y.Rollback();
                x.Rollback();
            }
        }
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Seed(a);
            const string update = "UPDATE IndirectRoots SET Id=40001 WHERE Id=100";
            const string delete = "DELETE FROM IndirectRoots WHERE Id=40000";
            // Both paths change a branch primary key. The old and replacement
            // leaf index pages conflict in either order, the middle page does not.
            foreach (string change in new[] { update, delete })
                foreach (bool reverse in new[] { false, true })
                    foreach (int id in new[] { 11, 2001, 4001 })
                        CheckOverlap(a, b, change, reverse, id, false);

            CheckOverlap(a, b, update, false, 2001, true);
            CheckOverlap(a, b, delete, true, 2002, true);
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        using (var c = new SqlCeCommand("SELECT l.Id,l.BranchId FROM IndirectLeaves l " +
            "INNER JOIN IndirectBranches b ON l.BranchId=b.Id INNER JOIN IndirectRoots r ON r.Id=b.Id ORDER BY l.Id", db))
        using (var r = c.ExecuteReader())
        {
            for (int i = 1; i <= 4200; i++)
            {
                if (i == 2001 || i == 2002) continue;
                int key = i == 10 ? 40001 : i == 4000 ? 0 : i * 10;
                if (!r.Read() || r.GetInt32(0) != i || r.GetInt32(1) != key)
                    throw new Exception("Unexpected indirect cascade at leaf " + i);
            }
            if (r.Read()) throw new Exception("Unexpected extra indirect leaf.");
        }
        using (var c = new SqlCeCommand("IndirectLeaves", db))
        {
            c.CommandType = CommandType.TableDirect;
            c.IndexName = "IX_IndirectLeaves";
            using (var r = c.ExecuteReader())
            {
                foreach (int key in new[] { 100, 40000, 20010, 20020 })
                    if (r.Seek(DbSeekOptions.FirstEqual, key)) throw new Exception("Stale indirect key " + key);
                foreach (int key in new[] { 40001, 0 })
                    if (!r.Seek(DbSeekOptions.FirstEqual, key) || !r.Read() || r.GetInt32(0) != (key == 0 ? 4000 : 10))
                        throw new Exception("Missing indirect key " + key);
            }
        }
    }
}
