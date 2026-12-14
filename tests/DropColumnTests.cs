using System;
using System.Data;
using System.Data.SqlServerCe;

public static class DropColumnTests
{
    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    static void Reject(SqlCeCommand q, string sql, int code, int hresult)
    {
        try { Execute(q, sql); }
        catch (SqlCeException e)
        {
            if (e.NativeError == code && e.HResult == hresult) return;
            throw new Exception(sql, e);
        }
        throw new Exception("Accepted " + sql);
    }

    static void Check(SqlCeCommand q, string sql, object expected)
    {
        q.CommandText = sql;
        if (!Equals(expected, q.ExecuteScalar())) throw new Exception(sql);
    }

    static string Payload() { return new string('界', 6000); }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Execute(q, "CREATE TABLE Parents (Id int PRIMARY KEY)");
            Execute(q, "INSERT INTO Parents VALUES(7)");
            Execute(q, "CREATE TABLE Entries (Unused int DEFAULT 8, Flag bit, OldText nvarchar(32), " +
                "Id int IDENTITY PRIMARY KEY, RefId int, KeepFlag bit, Label nvarchar(32), OldData ntext, " +
                "Body ntext, Qty int DEFAULT 11, CONSTRAINT FK_Ref FOREIGN KEY(RefId) REFERENCES Parents(Id))");
            Execute(q, "CREATE INDEX IX_Label ON Entries(Label DESC, Qty)");
            q.Parameters.Add("@data", SqlDbType.NText).Value = Payload();
            Execute(q, "INSERT INTO Entries(Flag,OldText,RefId,KeepFlag,Label,OldData,Body) " +
                "VALUES(0,'removed',7,1,'Alpha',@data,@data)");
            q.Parameters.Clear();
            Execute(q, "INSERT INTO Entries(RefId) VALUES(7)");
        }
    }

    static void Drop(SqlCeCommand q)
    {
        foreach (string column in new[] { "Unused", "Flag", "OldText", "OldData" })
            Execute(q, "ALTER TABLE Entries DROP COLUMN [" + column + "]");
        Check(q, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Entries'", 6);
        Check(q, "SELECT Body FROM Entries WHERE Id=1", Payload());
        Check(q, "SELECT Label FROM Entries WHERE Id=2", DBNull.Value);
    }

    public static void Change(string path)
    {
        using (var db = new SqlCeConnection("Data Source=" + path))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Reject(q, "ALTER TABLE Parents DROP COLUMN Id", 25073, -2147467259);
            Reject(q, "ALTER TABLE Entries DROP COLUMN Missing", 0, -2147217903);
            foreach (string column in new[] { "Id", "RefId", "Label", "Qty" })
                Reject(q, "ALTER TABLE Entries DROP COLUMN " + column, 0, -2147217776);
            using (var tx = db.BeginTransaction())
            using (var change = new SqlCeCommand("", db, tx))
            {
                Drop(change);
                tx.Rollback();
            }
            Check(q, "SELECT Unused FROM Entries WHERE Id=1", 8);
            Check(q, "SELECT OldData FROM Entries WHERE Id=1", Payload());
            using (var tx = db.BeginTransaction())
            using (var change = new SqlCeCommand("", db, tx))
            {
                Drop(change);
                Execute(change, "ALTER TABLE Entries ADD Unused int DEFAULT 19");
                tx.Commit(CommitMode.Immediate);
            }
        }
    }

    public static void Verify(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid file after dropping columns.");
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Check(q, "SELECT Body FROM Entries WHERE Id=1", Payload());
            Check(q, "SELECT KeepFlag FROM Entries WHERE Id=1", true);
            Check(q, "SELECT Label FROM Entries WHERE Id=1", "Alpha");
            Check(q, "SELECT Qty FROM Entries WHERE Id=1", 11);
            Check(q, "SELECT Unused FROM Entries WHERE Id=2", 19);
            Execute(q, "INSERT INTO Entries(RefId,Label) VALUES(7,'Beta')");
            Check(q, "SELECT Id FROM Entries WHERE Label='Beta'", 3);
            Reject(q, "INSERT INTO Entries(RefId) VALUES(99)", 25026, -2147217873);
        }
    }
}
