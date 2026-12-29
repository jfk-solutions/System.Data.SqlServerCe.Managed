using System;
using System.Data;
using System.Data.SqlServerCe;

public static class CascadeLeafTests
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
        throw new Exception("Missing cascade leaf conflict for " + sql);
    }

    static void Seed(SqlCeConnection db)
    {
        Exec(db, "CREATE TABLE LeafTeams(Id int NOT NULL)");
        Exec(db, "CREATE TABLE LeafEdges(Id int NOT NULL, Team int, V int)");
        using (var tx = db.BeginTransaction())
        using (var parent = new SqlCeCommand("INSERT LeafTeams VALUES(@t)", db, tx))
        using (var child = new SqlCeCommand("INSERT LeafEdges VALUES(@i,@t,0)", db, tx))
        {
            var team = parent.Parameters.Add("@t", SqlDbType.Int);
            var id = child.Parameters.Add("@i", SqlDbType.Int);
            var reference = child.Parameters.Add("@t", SqlDbType.Int);
            for (int i = 1; i <= 4200; i++)
            {
                team.Value = reference.Value = i * 10;
                id.Value = i;
                parent.ExecuteNonQuery();
                child.ExecuteNonQuery();
            }
            tx.Commit();
        }
        Exec(db, "ALTER TABLE LeafTeams ADD CONSTRAINT PK_LeafTeams PRIMARY KEY(Id)");
        Exec(db, "ALTER TABLE LeafEdges ADD CONSTRAINT PK_LeafEdges PRIMARY KEY(Id)");
        Exec(db, "CREATE INDEX IX_LeafEdges ON LeafEdges(Team)");
        Exec(db, "ALTER TABLE LeafEdges ADD CONSTRAINT FK_LeafTeams FOREIGN KEY(Team) REFERENCES LeafTeams(Id) " +
            "ON UPDATE CASCADE ON DELETE CASCADE");
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Seed(a);
            // Both the original and the replacement secondary leaves are busy.
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE LeafTeams SET Id=40001 WHERE Id=100");
                Blocked(b, "DELETE FROM LeafEdges WHERE Id=11");
                Blocked(b, "DELETE FROM LeafEdges WHERE Id=4001");
                Exec(b, y, "DELETE FROM LeafEdges WHERE Id=2001");
                y.Rollback();
                x.Rollback();
            }
            // NULL sorts into the first leaf, even when the old key is distant.
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE LeafTeams SET Id=101 WHERE Id=100");
                Blocked(b, "DELETE FROM LeafEdges WHERE Id=11");
                Blocked(b, "INSERT LeafEdges VALUES(5000,NULL,1)");
                Blocked(b, "UPDATE LeafEdges SET Team=NULL WHERE Id=4001");
                Exec(b, "DELETE FROM LeafEdges WHERE Id=4010");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "UPDATE LeafTeams SET Id=20001 WHERE Id=20000");
                Blocked(b, "UPDATE LeafEdges SET Team=NULL WHERE Id=2001");
                Blocked(b, "INSERT LeafEdges VALUES(5000,40010,1)");
                Exec(b, y, "UPDATE LeafEdges SET Team=NULL WHERE Id=4001");
                x.Commit();
                y.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE LeafTeams SET Id=20011 WHERE Id=20010");
                Exec(b, "INSERT LeafEdges VALUES(5000,NULL,1)");
                x.Commit();
            }
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM LeafTeams WHERE Id=101");
                Blocked(b, "DELETE FROM LeafEdges WHERE Id=4002");
                Blocked(b, "UPDATE LeafEdges SET V=1 WHERE Id=4002");
                x.Rollback();
            }
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        using (var c = new SqlCeCommand("SELECT Id,Team,V FROM LeafEdges ORDER BY Id", db))
        using (var r = c.ExecuteReader())
        {
            for (int i = 1; i <= 4200; i++)
            {
                if (i == 4010) continue;
                int team = i * 10 + (i == 10 || i == 2000 || i == 2001 ? 1 : 0);
                if (!r.Read() || r.GetInt32(0) != i || r.GetInt32(2) != 0 ||
                    (i == 4001 ? !r.IsDBNull(1) : r.GetInt32(1) != team))
                    throw new Exception("Unexpected cascaded child " + i);
            }
            if (!r.Read() || r.GetInt32(0) != 5000 || !r.IsDBNull(1) || r.GetInt32(2) != 1 || r.Read())
                throw new Exception("Missing independent NULL insert or unexpected child.");
        }
        using (var c = new SqlCeCommand("LeafEdges", db))
        {
            c.CommandType = CommandType.TableDirect;
            c.IndexName = "IX_LeafEdges";
            using (var r = c.ExecuteReader())
            {
                foreach (int key in new[] { 100, 20000, 20010, 40001, 40010, 40100 })
                    if (r.Seek(DbSeekOptions.FirstEqual, key)) throw new Exception("Stale cascade index key " + key);
                foreach (int key in new[] { 101, 20001, 20011 })
                    if (!r.Seek(DbSeekOptions.FirstEqual, key) || !r.Read() || r.GetInt32(0) != key / 10)
                        throw new Exception("Missing cascade index key " + key);
            }
        }
    }
}
