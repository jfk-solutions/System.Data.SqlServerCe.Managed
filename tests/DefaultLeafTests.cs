using System;
using System.Data;
using System.Data.SqlServerCe;

public static class DefaultLeafTests
{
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
        throw new Exception("Missing delete action conflict for " + sql);
    }

    static void Seed(SqlCeConnection db, string parent, string child, bool useDefault)
    {
        Exec(db, "CREATE TABLE " + parent + "(Id int NOT NULL)");
        Exec(db, "CREATE TABLE " + child + "(Id int NOT NULL, Team int DEFAULT 40000, V int)");
        using (var tx = db.BeginTransaction())
        using (var p = new SqlCeCommand("INSERT " + parent + " VALUES(@t)", db, tx))
        using (var c = new SqlCeCommand("INSERT " + child + " VALUES(@i,@t,0)", db, tx))
        {
            var team = p.Parameters.Add("@t", SqlDbType.Int);
            var id = c.Parameters.Add("@i", SqlDbType.Int);
            var reference = c.Parameters.Add("@t", SqlDbType.Int);
            for (int i = 1; i <= 4200; i++)
            {
                team.Value = reference.Value = i * 10;
                id.Value = i;
                p.ExecuteNonQuery();
                c.ExecuteNonQuery();
            }
            tx.Commit();
        }
        Exec(db, "ALTER TABLE " + parent + " ADD CONSTRAINT PK_" + parent + " PRIMARY KEY(Id)");
        Exec(db, "ALTER TABLE " + child + " ADD CONSTRAINT PK_" + child + " PRIMARY KEY(Id)");
        Exec(db, "CREATE INDEX IX_" + child + " ON " + child + "(Team)");
        Exec(db, "ALTER TABLE " + child + " ADD CONSTRAINT FK_" + child + " FOREIGN KEY(Team) REFERENCES " +
            parent + "(Id) ON DELETE SET " + (useDefault ? "DEFAULT" : "NULL"));
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            RunCase(a, b, "NullLeafTeams", "NullLeafEdges", false);
            RunCase(a, b, "DefaultLeafTeams", "DefaultLeafEdges", true);
            Verify(b);
        }
    }

    static void RunCase(SqlCeConnection a, SqlCeConnection b, string parent, string child, bool useDefault)
    {
        Seed(a, parent, child, useDefault);
        string remove = "DELETE FROM " + parent + " WHERE Id=20000";
        string deleteChild = "DELETE FROM " + child + " WHERE Id=";
        string insertNull = "INSERT " + child + " VALUES(5000,NULL,1)";
        using (var x = a.BeginTransaction())
        {
            Exec(a, x, remove);
            Blocked(b, "UPDATE " + child + " SET V=99 WHERE Id=2000");
            Blocked(b, deleteChild + "2001");
            // Both actions remove 20000. Only SET NULL writes the first leaf.
            Blocked(b, deleteChild + (useDefault ? "4001" : "11"));
            if (useDefault) Exec(b, insertNull);
            else Blocked(b, insertNull);
            Exec(b, "UPDATE " + child + " SET V=1 WHERE Id=2001");
            x.Rollback();
        }
        using (var c = new SqlCeCommand("SELECT Team FROM " + child + " WHERE Id=2000", b))
            if (Convert.ToInt32(c.ExecuteScalar()) != 20000)
                throw new Exception("Delete action did not roll back for " + child);
        using (var x = a.BeginTransaction())
        using (var y = b.BeginTransaction())
        {
            Exec(a, x, remove);
            Exec(b, y, deleteChild + (useDefault ? "11" : "4001"));
            if (useDefault) { x.Commit(); y.Commit(); }
            else { y.Commit(); x.Commit(); }
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        VerifyCase(db, "NullLeafTeams", "NullLeafEdges", false);
        VerifyCase(db, "DefaultLeafTeams", "DefaultLeafEdges", true);
    }

    static void VerifyCase(SqlCeConnection db, string parent, string child, bool useDefault)
    {
        using (var c = new SqlCeCommand("SELECT COUNT(*) FROM " + parent + " WHERE Id=20000", db))
            if (Convert.ToInt32(c.ExecuteScalar()) != 0) throw new Exception("Parent survived in " + parent);
        int deleted = useDefault ? 11 : 4001;
        using (var c = new SqlCeCommand("SELECT Id,Team,V FROM " + child + " ORDER BY Id", db))
        using (var r = c.ExecuteReader())
        {
            for (int i = 1; i <= 4200; i++)
            {
                if (i == deleted) continue;
                if (!r.Read() || r.GetInt32(0) != i || r.GetInt32(2) != (i == 2001 ? 1 : 0) ||
                    (i == 2000 && !useDefault ? !r.IsDBNull(1) : r.GetInt32(1) != (i == 2000 ? 40000 : i * 10)))
                    throw new Exception("Unexpected row in " + child + " at " + i);
            }
            if (useDefault && (!r.Read() || r.GetInt32(0) != 5000 || !r.IsDBNull(1) || r.GetInt32(2) != 1))
                throw new Exception("Missing independent insert in " + child);
            if (r.Read()) throw new Exception("Unexpected extra row in " + child);
        }
        using (var c = new SqlCeCommand(child, db))
        {
            c.CommandType = CommandType.TableDirect;
            c.IndexName = "IX_" + child;
            using (var r = c.ExecuteReader())
            {
                if (r.Seek(DbSeekOptions.FirstEqual, 20000) || r.Seek(DbSeekOptions.FirstEqual, deleted * 10))
                    throw new Exception("Stale secondary key in " + child);
                if (!r.Seek(DbSeekOptions.FirstEqual, 40000)) throw new Exception("Missing destination key in " + child);
                int count = 0;
                while (r.Read() && r.GetInt32(1) == 40000) count++;
                if (count != (useDefault ? 2 : 1)) throw new Exception("Incorrect destination count in " + child);
            }
        }
    }
}
