using System;
using System.Data.SqlServerCe;

public static class IndexedCascadeTests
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
        throw new Exception("Expected indexed cascade conflict for " + sql);
    }

    static void Check(SqlCeConnection db, string sql, int expected)
    {
        using (var c = new SqlCeCommand(sql, db))
            if (Convert.ToInt32(c.ExecuteScalar()) != expected)
                throw new Exception("Unexpected indexed cascade result for " + sql);
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, "CREATE TABLE IndexedHubs(Id int PRIMARY KEY)");
            Exec(a, "CREATE TABLE IndexedSpokes(Id int PRIMARY KEY, HubId int REFERENCES IndexedHubs(Id) " +
                "ON UPDATE CASCADE ON DELETE CASCADE, V int)");
            Exec(a, "CREATE INDEX IX_SpokesHub ON IndexedSpokes(HubId)");
            Exec(a, "CREATE TABLE IndexedNotes(Id int PRIMARY KEY, V int)");
            Exec(a, "INSERT IndexedNotes VALUES(1,0)");
            Exec(a, "INSERT IndexedHubs VALUES(1)");
            Exec(a, "INSERT IndexedHubs VALUES(2)");
            Exec(a, "INSERT IndexedHubs VALUES(3)");
            Exec(a, "INSERT IndexedSpokes VALUES(1,1,10)");
            Exec(a, "INSERT IndexedSpokes VALUES(2,2,20)");
            Exec(a, "INSERT IndexedSpokes VALUES(3,1,30)");
            Exec(a, "INSERT IndexedSpokes VALUES(4,NULL,40)");

            // Hub 3 has no children. Only a new reference needs the parent.
            foreach (string change in new[] { "UPDATE IndexedHubs SET Id=9 WHERE Id=3", "DELETE FROM IndexedHubs WHERE Id=3" })
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, change);
                Blocked(b, "INSERT IndexedSpokes VALUES(6,2,60)");
                Exec(b, "INSERT IndexedSpokes VALUES(5,NULL,50)");
                Exec(b, "DELETE FROM IndexedSpokes WHERE Id=5");
                x.Rollback();
            }

            // The secondary index changes, but unrelated data rows are writable.
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE IndexedHubs SET Id=9 WHERE Id=1");
                Blocked(b, "UPDATE IndexedSpokes SET V=99 WHERE Id=1");
                Blocked(b, "UPDATE IndexedSpokes SET V=99 WHERE Id=3");
                Blocked(b, "UPDATE IndexedSpokes SET HubId=NULL WHERE Id=2");
                Blocked(b, "INSERT IndexedSpokes VALUES(5,NULL,50)");
                Blocked(b, "DELETE FROM IndexedSpokes WHERE Id=2");
                Exec(b, "UPDATE IndexedSpokes SET V=V+1 WHERE Id=2");
                Exec(b, "UPDATE IndexedSpokes SET V=V+1 WHERE Id=4");
                Exec(b, "UPDATE IndexedNotes SET V=V+1 WHERE Id=1");
                x.Commit();
            }
            Check(b, "SELECT V FROM IndexedSpokes WHERE Id=2", 21);
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM IndexedHubs WHERE Id=9");
                Blocked(b, "UPDATE IndexedSpokes SET V=99 WHERE Id=2");
                Blocked(b, "UPDATE IndexedSpokes SET V=99 WHERE Id=4");
                Blocked(b, "INSERT IndexedSpokes VALUES(5,NULL,50)");
                Exec(b, "UPDATE IndexedNotes SET V=V+1 WHERE Id=1");
                x.Rollback();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(a, x, "DELETE FROM IndexedHubs WHERE Id=2");
                Exec(b, y, "UPDATE IndexedNotes SET V=V+1 WHERE Id=1");
                x.Commit();
                y.Commit();
            }
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        Check(db, "SELECT COUNT(*) FROM IndexedHubs WHERE Id IN (3,9)", 2);
        Check(db, "SELECT COUNT(*) FROM IndexedSpokes", 3);
        Check(db, "SELECT COUNT(*) FROM IndexedSpokes WHERE (Id=1 AND HubId=9 AND V=10) OR " +
            "(Id=3 AND HubId=9 AND V=30) OR (Id=4 AND HubId IS NULL AND V=41)", 3);
        Check(db, "SELECT V FROM IndexedNotes WHERE Id=1", 3);
        using (var c = new SqlCeCommand("IndexedSpokes", db))
        {
            c.CommandType = System.Data.CommandType.TableDirect;
            c.IndexName = "IX_SpokesHub";
            using (var r = c.ExecuteReader())
            {
                if (r.Seek(DbSeekOptions.FirstEqual, 1) || r.Seek(DbSeekOptions.FirstEqual, 2) ||
                    !r.Seek(DbSeekOptions.FirstEqual, 9) || !r.Read() || r.GetInt32(1) != 9 ||
                    !r.Read() || r.GetInt32(1) != 9)
                    throw new Exception("Inconsistent child index after cascade.");
            }
        }
    }
}
