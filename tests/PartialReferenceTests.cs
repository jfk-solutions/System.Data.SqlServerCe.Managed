using System;
using System.Data.SqlServerCe;

public static class PartialReferenceTests
{
    const string Move = "UPDATE PartialTeams SET Id=9 WHERE Id=1";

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
                throw new Exception("Unexpected partial reference result for " + sql);
    }

    static void CheckOriginal(SqlCeConnection db)
    {
        Check(db, "SELECT COUNT(*) FROM PartialTeams WHERE Id=1", 1);
        Check(db, "SELECT COUNT(*) FROM PartialAssignments WHERE Team=1", 3);
    }

    public static void Run(string cs)
    {
        using (var a = new SqlCeConnection(cs))
        using (var b = new SqlCeConnection(cs))
        {
            a.Open();
            b.Open();
            Exec(a, "CREATE TABLE PartialTeams(Id int PRIMARY KEY)");
            Exec(a, "CREATE TABLE PartialSites(Team int NOT NULL, Site int NOT NULL, V int, PRIMARY KEY(Team,Site))");
            Exec(a, "CREATE TABLE PartialAssignments(Id int PRIMARY KEY, Team int, Site int, V int, " +
                "CONSTRAINT FK_PartialTeams FOREIGN KEY(Team) REFERENCES PartialTeams(Id) ON UPDATE CASCADE, " +
                "CONSTRAINT FK_PartialSites FOREIGN KEY(Team,Site) REFERENCES PartialSites(Team,Site))");
            Exec(a, "INSERT PartialTeams VALUES(1)");
            Exec(a, "INSERT PartialTeams VALUES(2)");
            Exec(a, "INSERT PartialSites VALUES(1,1,0)");
            Exec(a, "INSERT PartialSites VALUES(1,2,0)");
            Exec(a, "INSERT PartialSites VALUES(2,1,0)");
            Exec(a, "INSERT PartialSites VALUES(8,1,0)");
            Exec(a, "INSERT PartialSites VALUES(9,1,0)");
            Exec(a, "INSERT PartialSites VALUES(9,2,0)");
            Exec(a, "INSERT PartialSites VALUES(9,3,0)");
            Exec(a, "INSERT PartialAssignments VALUES(1,1,1,0)");
            Exec(a, "INSERT PartialAssignments VALUES(2,1,2,0)");
            Exec(a, "INSERT PartialAssignments VALUES(3,1,NULL,0)");
            Exec(a, "INSERT PartialAssignments VALUES(4,2,1,0)");
            Exec(a, "INSERT PartialAssignments VALUES(5,NULL,1,0)");

            // Only (8,1) exists. Failure on (8,2) must undo the entire statement.
            ExpectError(a, "UPDATE PartialTeams SET Id=8 WHERE Id=1", 25026);
            CheckOriginal(b);
            using (var x = a.BeginTransaction())
            {
                using (var c = new SqlCeCommand(Move, a, x)) c.ExecuteNonQuery();
                ExpectError(b, "UPDATE PartialSites SET V=99 WHERE Team=9 AND Site=1", 25090);
                ExpectError(b, "UPDATE PartialSites SET V=99 WHERE Team=9 AND Site=2", 25090);
                Exec(b, "UPDATE PartialSites SET V=V+1 WHERE Team=9 AND Site=3");
                Exec(b, "UPDATE PartialSites SET V=V+1 WHERE Team=1 AND Site=1");
                x.Rollback();
            }
            CheckOriginal(b);
            using (var x = a.BeginTransaction())
            {
                using (var c = new SqlCeCommand(Move, a, x)) c.ExecuteNonQuery();
                ExpectError(b, "UPDATE PartialAssignments SET V=99 WHERE Id=2", 25090);
                ExpectError(b, "UPDATE PartialAssignments SET V=99 WHERE Id=3", 25090);
                Exec(b, "UPDATE PartialAssignments SET V=V+1 WHERE Id=4");
                Exec(b, "UPDATE PartialAssignments SET V=V+1 WHERE Id=5");
                x.Commit();
            }
            Exec(b, "UPDATE PartialSites SET V=V+1 WHERE Team=9 AND Site=2");
            Verify(b);
        }
    }

    public static void Verify(SqlCeConnection db)
    {
        Check(db, "SELECT COUNT(*) FROM PartialTeams WHERE Id IN (2,9)", 2);
        Check(db, "SELECT COUNT(*) FROM PartialAssignments WHERE (Id=1 AND Team=9 AND Site=1 AND V=0) OR " +
            "(Id=2 AND Team=9 AND Site=2 AND V=0) OR (Id=3 AND Team=9 AND Site IS NULL AND V=0) OR " +
            "(Id=4 AND Team=2 AND Site=1 AND V=1) OR (Id=5 AND Team IS NULL AND Site=1 AND V=1)", 5);
        Check(db, "SELECT COUNT(*) FROM PartialSites WHERE V=1 AND ((Team=1 AND Site=1) OR (Team=9 AND Site IN (2,3)))", 3);
        Check(db, "SELECT COUNT(*) FROM PartialSites WHERE V=0", 4);
    }
}
