using System;
using System.Data.SqlServerCe;

public static class MultiplePathTests
{
    const string CreatePaths = "CREATE TABLE PathEdges(Id int PRIMARY KEY, FromId int, ToId int, V int, " +
        "CONSTRAINT FK_PathFrom FOREIGN KEY(FromId) REFERENCES PathNodes(Id) ON UPDATE CASCADE, " +
        "CONSTRAINT FK_PathTo FOREIGN KEY(ToId) REFERENCES PathNodes(Id)";

    static void Exec(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void ExpectError(SqlCeConnection db, string sql, int code)
    {
        try { Exec(db, sql); }
        catch (SqlCeException ex)
        {
            if (ex.NativeError == code) return;
            throw;
        }
        throw new Exception("Expected error " + code + " for " + sql);
    }

    static void Check(SqlCeConnection db, string sql, int expected)
    {
        using (var c = new SqlCeCommand(sql, db))
            if (Convert.ToInt32(c.ExecuteScalar()) != expected)
                throw new Exception("Unexpected multiple path result for " + sql);
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, "CREATE TABLE PathNodes(Id int PRIMARY KEY, V int)");
            ExpectError(a, CreatePaths + " ON UPDATE CASCADE)", 25083);
            Exec(a, CreatePaths + ")");
            Exec(a, "INSERT PathNodes VALUES(1,0)");
            Exec(a, "INSERT PathNodes VALUES(2,0)");
            Exec(a, "INSERT PathNodes VALUES(3,0)");
            Exec(a, "INSERT PathEdges VALUES(1,1,2,0)");
            Exec(a, "INSERT PathEdges VALUES(2,2,3,0)");
            Exec(a, "INSERT PathEdges VALUES(3,1,NULL,0)");

            // Node 2 is referenced by both constraints. The NO ACTION
            // reference prevents even the cascading side from changing.
            ExpectError(a, "UPDATE PathNodes SET Id=8 WHERE Id=2", 25025);
            Check(b, "SELECT FromId FROM PathEdges WHERE Id=2", 2);
            using (var x = a.BeginTransaction())
            {
                using (var c = new SqlCeCommand("UPDATE PathNodes SET Id=9 WHERE Id=1", a, x)) c.ExecuteNonQuery();
                ExpectError(b, "UPDATE PathNodes SET V=99 WHERE Id=2", 25090);
                ExpectError(b, "UPDATE PathEdges SET V=99 WHERE Id=1", 25090);
                ExpectError(b, "UPDATE PathEdges SET V=99 WHERE Id=3", 25090);
                Exec(b, "UPDATE PathEdges SET V=V+1 WHERE Id=2");
                x.Rollback();
            }
            Check(b, "SELECT COUNT(*) FROM PathEdges WHERE FromId=1", 2);
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                using (var c = new SqlCeCommand("UPDATE PathNodes SET Id=9 WHERE Id=1", a, x)) c.ExecuteNonQuery();
                ExpectError(b, "UPDATE PathEdges SET ToId=2 WHERE Id=2", 25090);
                ExpectError(b, "UPDATE PathEdges SET FromId=3 WHERE Id=2", 25090);
                using (var c = new SqlCeCommand("UPDATE PathEdges SET V=V+1 WHERE Id=2", b, y)) c.ExecuteNonQuery();
                x.Commit();
                y.Commit();
            }
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        Check(db, "SELECT COUNT(*) FROM PathNodes WHERE Id IN (2,3,9) AND V=0", 3);
        Check(db, "SELECT COUNT(*) FROM PathEdges WHERE (Id=1 AND FromId=9 AND ToId=2 AND V=0) OR " +
            "(Id=2 AND FromId=2 AND ToId=3 AND V=2) OR (Id=3 AND FromId=9 AND ToId IS NULL AND V=0)", 3);
    }
}
