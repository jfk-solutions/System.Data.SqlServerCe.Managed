using System;
using System.Data.SqlServerCe;

public static class AlternateReferenceTests
{
    const string Move = "UPDATE AltOrigin SET Id=9 WHERE Id=1";
    const string Destination = "UPDATE AltMirror SET V=V+1 WHERE Id=104";
    const string Previous = "UPDATE AltMirror SET V=V+1 WHERE Id=103";

    static void Exec(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void Exec(SqlCeConnection db, string sql, SqlCeTransaction tx)
    {
        using (var c = new SqlCeCommand(sql, db, tx)) c.ExecuteNonQuery();
    }

    static void Reject(SqlCeConnection db, string sql, int code)
    {
        try { Exec(db, sql); }
        catch (SqlCeException ex)
        {
            if (ex.NativeError == code) return;
            throw;
        }
        throw new Exception("Expected error " + code + " for " + sql);
    }

    static void Count(SqlCeConnection db, string sql, int count)
    {
        using (var c = new SqlCeCommand(sql, db))
            if (Convert.ToInt32(c.ExecuteScalar()) != count)
                throw new Exception("Unexpected alternate reference result for " + sql);
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, "CREATE TABLE AltOrigin(Id int PRIMARY KEY)");
            Exec(a, "CREATE TABLE AltMirror(Id int PRIMARY KEY, RefNo int NOT NULL UNIQUE, V int)");
            Exec(a, "CREATE TABLE AltLink(Id int PRIMARY KEY, K int, V int, " +
                "FOREIGN KEY(K) REFERENCES AltOrigin(Id) ON UPDATE CASCADE, " +
                "FOREIGN KEY(K) REFERENCES AltMirror(RefNo))");
            Exec(a, "INSERT AltOrigin VALUES(1)");
            Exec(a, "INSERT AltOrigin VALUES(2)");
            Exec(a, "INSERT AltMirror VALUES(103,1,0)");
            Exec(a, "INSERT AltMirror VALUES(104,9,0)");
            Exec(a, "INSERT AltMirror VALUES(9,2,0)");
            Exec(a, "INSERT AltLink VALUES(1,1,0)");
            Exec(a, "INSERT AltLink VALUES(2,2,0)");
            Reject(a, "UPDATE AltOrigin SET Id=8 WHERE Id=1", 25026);
            using (var y = b.BeginTransaction())
            {
                Exec(b, Destination, y);
                Reject(a, Move, 25090);
                y.Rollback();
            }
            using (var x = a.BeginTransaction())
            using (var y = b.BeginTransaction())
            {
                Exec(b, Previous, y);
                Exec(a, Move, x);
                x.Rollback();
                y.Commit();
            }
            Count(b, "SELECT COUNT(*) FROM AltLink WHERE Id=1 AND K=1", 1);
            using (var x = a.BeginTransaction())
            {
                Exec(a, Move, x);
                Reject(b, Destination, 25090);
                Reject(b, "UPDATE AltLink SET V=99 WHERE Id=1", 25090);
                // RefNo=9 belongs to row 104. Row 9 must remain writable.
                Exec(b, "UPDATE AltMirror SET V=3 WHERE Id=9");
                Exec(b, Previous);
                Exec(b, "UPDATE AltLink SET V=5 WHERE Id=2");
                x.Commit();
            }
            Exec(b, Destination);
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        Count(db, "SELECT COUNT(*) FROM AltOrigin WHERE Id IN (2,9)", 2);
        Count(db, "SELECT COUNT(*) FROM AltMirror WHERE (Id=103 AND RefNo=1 AND V=2) OR " +
            "(Id=104 AND RefNo=9 AND V=1) OR (Id=9 AND RefNo=2 AND V=3)", 3);
        Count(db, "SELECT COUNT(*) FROM AltLink WHERE (Id=1 AND K=9 AND V=0) OR (Id=2 AND K=2 AND V=5)", 2);
    }
}
