using System;
using System.Data.SqlServerCe;

public static class SharedForeignKeyTests
{
    const string Move = "UPDATE SharedTeams SET Id=9 WHERE Id=1";
    const string OldSite = "UPDATE SharedSites SET V=V+1 WHERE Id=1";
    const string NewSite = "UPDATE SharedSites SET V=V+1 WHERE Id=9";

    static void Exec(SqlCeConnection db, string sql)
    {
        using (var c = new SqlCeCommand(sql, db)) c.ExecuteNonQuery();
    }

    static void Exec(SqlCeConnection db, SqlCeTransaction tx, string sql)
    {
        using (var c = new SqlCeCommand(sql, db, tx)) c.ExecuteNonQuery();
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
                throw new Exception("Unexpected shared foreign key result for " + sql);
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, "CREATE TABLE SharedTeams(Id int PRIMARY KEY)");
            Exec(a, "CREATE TABLE SharedSites(Id int PRIMARY KEY, V int)");
            Exec(a, "CREATE TABLE SharedAssignments(Id int PRIMARY KEY, K int, V int, " +
                "CONSTRAINT FK_SharedTeams FOREIGN KEY(K) REFERENCES SharedTeams(Id) ON UPDATE CASCADE, " +
                "CONSTRAINT FK_SharedSites FOREIGN KEY(K) REFERENCES SharedSites(Id))");
            Exec(a, "INSERT SharedTeams VALUES(1)");
            Exec(a, "INSERT SharedTeams VALUES(2)");
            Exec(a, "INSERT SharedTeams VALUES(3)");
            Exec(a, "INSERT SharedSites VALUES(1,0)");
            Exec(a, "INSERT SharedSites VALUES(2,0)");
            Exec(a, "INSERT SharedSites VALUES(9,0)");
            Exec(a, "INSERT SharedAssignments VALUES(1,1,0)");
            Exec(a, "INSERT SharedAssignments VALUES(2,2,0)");
            Exec(a, "INSERT SharedAssignments VALUES(3,NULL,0)");

            ExpectError(a, "UPDATE SharedTeams SET Id=8 WHERE Id=1", 25026);
            Check(b, "SELECT K FROM SharedAssignments WHERE Id=1", 1);
            Check(b, "SELECT COUNT(*) FROM SharedTeams WHERE Id=1", 1);

            // No child references team 3, so site 9 needs no reservation.
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE SharedTeams SET Id=9 WHERE Id=3");
                Exec(b, NewSite);
                x.Rollback();
            }
            using (var y = b.BeginTransaction())
            {
                Exec(b, y, NewSite);
                ExpectError(a, Move, 25090);
                y.Rollback();
            }
            using (var y = b.BeginTransaction())
            using (var x = a.BeginTransaction())
            {
                Exec(b, y, OldSite);
                Exec(a, x, Move);
                x.Rollback();
                y.Commit();
            }
            Check(b, "SELECT K FROM SharedAssignments WHERE Id=1", 1);
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, Move);
                ExpectError(b, NewSite, 25090);
                ExpectError(b, "UPDATE SharedAssignments SET V=99 WHERE Id=1", 25090);
                ExpectError(b, "UPDATE SharedAssignments SET K=2 WHERE Id=3", 25090);
                Exec(b, OldSite);
                Exec(b, "UPDATE SharedAssignments SET V=V+1 WHERE Id=2");
                Exec(b, "UPDATE SharedAssignments SET V=V+1 WHERE Id=3");
                x.Commit();
            }
            Exec(b, NewSite);
            Exec(a, "CREATE TABLE PairOrigin(A int NOT NULL, B int NOT NULL, PRIMARY KEY(A,B))");
            Exec(a, "CREATE TABLE PairMirror(B int NOT NULL, A int NOT NULL, V int, PRIMARY KEY(B,A))");
            Exec(a, "CREATE TABLE PairLink(Id int PRIMARY KEY, X int, Y int, V int, " +
                "FOREIGN KEY(X,Y) REFERENCES PairOrigin(A,B) ON UPDATE CASCADE, " +
                "FOREIGN KEY(Y,X) REFERENCES PairMirror(B,A))");
            Exec(a, "INSERT PairOrigin VALUES(1,2)");
            Exec(a, "INSERT PairMirror VALUES(2,1,0)");
            Exec(a, "INSERT PairMirror VALUES(4,3,0)");
            Exec(a, "INSERT PairMirror VALUES(3,4,0)");
            Exec(a, "INSERT PairLink VALUES(1,1,2,0)");
            Exec(a, "INSERT PairLink VALUES(2,1,NULL,0)");
            using (var x = a.BeginTransaction())
            {
                Exec(a, x, "UPDATE PairOrigin SET B=4, A=3 WHERE A=1 AND B=2");
                ExpectError(b, "UPDATE PairMirror SET V=1 WHERE B=4 AND A=3", 25090);
                Exec(b, "UPDATE PairMirror SET V=2 WHERE B=3 AND A=4");
                Exec(b, "UPDATE PairLink SET V=3 WHERE Id=2");
                x.Commit();
            }
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        Check(db, "SELECT COUNT(*) FROM PairLink WHERE (Id=1 AND X=3 AND Y=4 AND V=0) OR " +
            "(Id=2 AND X=1 AND Y IS NULL AND V=3)", 2);
        Check(db, "SELECT COUNT(*) FROM PairMirror WHERE (B=4 AND A=3 AND V=0) OR (B=3 AND A=4 AND V=2)", 2);
        Check(db, "SELECT COUNT(*) FROM SharedTeams WHERE Id IN (2,3,9)", 3);
        Check(db, "SELECT COUNT(*) FROM SharedSites WHERE (Id=1 AND V=2) OR (Id=2 AND V=0) OR (Id=9 AND V=2)", 3);
        Check(db, "SELECT COUNT(*) FROM SharedAssignments WHERE (Id=1 AND K=9 AND V=0) OR " +
            "(Id=2 AND K=2 AND V=1) OR (Id=3 AND K IS NULL AND V=1)", 3);
    }
}
