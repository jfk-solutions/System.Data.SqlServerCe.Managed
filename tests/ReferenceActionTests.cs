using System;
using System.Data.SqlServerCe;

// The same operations run on both sides of the native round trip.
public static class ReferenceActionTests
{
    static void Check(bool ok, string detail)
    {
        if (!ok) throw new Exception(detail);
    }

    static int Run(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        return q.ExecuteNonQuery();
    }

    static void Reject(SqlCeCommand q, string sql, int code)
    {
        try { Run(q, sql); }
        catch (SqlCeException error) { if (error.NativeError != code) throw; return; }
        throw new Exception("Expected error " + code);
    }

    static void Count(SqlCeCommand q, string source, int expected)
    {
        q.CommandText = "SELECT COUNT(*) FROM " + source;
        Check(object.Equals(q.ExecuteScalar(), expected), source);
    }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var q = db.CreateCommand())
            {
                Run(q, "CREATE TABLE Parents (A int, B int, PRIMARY KEY(A,B))");
                Run(q, "CREATE TABLE Children (A int, B int, PRIMARY KEY(A,B), CONSTRAINT FK_Child " +
                    "FOREIGN KEY(A,B) REFERENCES Parents(A,B) ON UPDATE CASCADE ON DELETE CASCADE)");
                Run(q, "CREATE TABLE Leaves (X int, Y int, CONSTRAINT FK_Leaf FOREIGN KEY(X,Y) " +
                    "REFERENCES Children(A,B) ON DELETE CASCADE ON UPDATE CASCADE)");
                Run(q, "CREATE TABLE OptionsList (X int DEFAULT 0, Y int DEFAULT 0, CONSTRAINT FK_Optional " +
                    "FOREIGN KEY(X,Y) REFERENCES Parents(A,B) ON DELETE SET DEFAULT ON UPDATE SET NULL)");
                Run(q, "CREATE TABLE Guards (X int NOT NULL, Y int NOT NULL, CONSTRAINT FK_Guard " +
                    "FOREIGN KEY(X,Y) REFERENCES Parents(A,B) ON UPDATE NO ACTION ON DELETE SET NULL)");
                Reject(q, "CREATE TABLE Nodes(Id int PRIMARY KEY, RefId int, CONSTRAINT FK_Loop " +
                    "FOREIGN KEY(RefId) REFERENCES Nodes(Id) ON UPDATE CASCADE)", 25553);
                Reject(q, "CREATE TABLE SplitPaths (A int, B int, FOREIGN KEY(A,B) REFERENCES Parents(A,B) " +
                    "ON UPDATE CASCADE, FOREIGN KEY(A,B) REFERENCES Children(A,B) ON UPDATE CASCADE)", 25083);
                Run(q, "INSERT INTO Parents VALUES(0,0)");
                Run(q, "INSERT INTO Parents VALUES(1,7)");
                Run(q, "INSERT INTO Children VALUES(1,7)");
                Run(q, "INSERT INTO Leaves VALUES(1,7)");
                Run(q, "INSERT INTO Leaves VALUES(NULL,7)");
            }
        }
    }

    public static void Exercise(string path, int id)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) Check(engine.Verify(), "Foreign key verification.");
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var q = db.CreateCommand())
            {
                Count(q, "INFORMATION_SCHEMA.REFERENTIAL_CONSTRAINTS WHERE CONSTRAINT_NAME='FK_Optional'" +
                    " AND UPDATE_RULE='SET NULL' AND DELETE_RULE='SET DEFAULT'", 1);
                Count(q, "Leaves WHERE X=" + id + " AND Y=7", 1);
                using (var tx = db.BeginTransaction())
                {
                    q.Transaction = tx;
                    Run(q, "INSERT INTO OptionsList VALUES(" + id + ",7)");
                    Run(q, "INSERT INTO Guards VALUES(" + id + ",7)");
                    Reject(q, "UPDATE Parents SET A=90 WHERE B=7", 25025);
                    Reject(q, "DELETE FROM Parents WHERE B=7", 25005);
                    Count(q, "Leaves WHERE X=" + id, 1);
                    Count(q, "OptionsList WHERE X=" + id, 1);
                    Run(q, "DELETE FROM Guards");
                    q.CommandText = "SELECT A,B FROM Parents WHERE B=7";
                    using (var cursor = q.ExecuteResultSet(ResultSetOptions.Updatable))
                    {
                        Check(cursor.Read(), "Missing parent.");
                        cursor.SetInt32(1, 8);
                        cursor.Update();
                    }
                    Count(q, "Leaves WHERE Y=8", 1);
                    Count(q, "OptionsList WHERE X IS NULL AND Y IS NULL", 1);
                    Run(q, "INSERT INTO OptionsList VALUES(" + id + ",8)");
                    Run(q, "DELETE FROM Parents WHERE B=0");
                    Reject(q, "DELETE FROM Parents WHERE B=8", 25026);
                    Count(q, "Leaves WHERE Y=8", 1);
                    Count(q, "OptionsList WHERE Y=8", 1);
                    Run(q, "INSERT INTO Parents VALUES(0,0)");
                    Run(q, "DELETE FROM Parents WHERE B=8");
                    Count(q, "OptionsList WHERE X=0 AND Y=0", 1);
                    Count(q, "Leaves", 1);
                    tx.Rollback();
                }
                q.Transaction = null;
                Count(q, "Leaves WHERE X=" + id, 1);
                Check(Run(q, "UPDATE Parents SET A=" + (id + 1) + " WHERE B=7") == 1, "Affected rows.");
                Count(q, "Children WHERE A=" + (id + 1), 1);
                Count(q, "Leaves WHERE X=" + (id + 1), 1);
                Count(q, "Leaves WHERE X IS NULL AND Y=7", 1);
            }
        }
    }
}
