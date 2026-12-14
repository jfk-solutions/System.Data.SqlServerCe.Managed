using System;
using System.Data.SqlServerCe;

public static class AlterColumnTests
{
    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    static void Check(SqlCeCommand q, string sql, object expected)
    {
        q.CommandText = sql;
        if (!Equals(expected, q.ExecuteScalar())) throw new Exception(sql);
    }

    static void Reject(SqlCeCommand q, string sql, int code, int result = -2147467259)
    {
        try { Execute(q, sql); }
        catch (SqlCeException e)
        {
            if (e.NativeError == code && e.HResult == result) return;
            throw new Exception(sql + " returned " + e.NativeError + " / " + e.HResult, e);
        }
        throw new Exception("Accepted " + sql);
    }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Execute(q, "CREATE TABLE Entries (Id int PRIMARY KEY, V nvarchar(10) NOT NULL, Qty int DEFAULT 7, " +
                "Flag bit, Label nvarchar(10), Code int NOT NULL, Body nvarchar(20))");
            Execute(q, "CREATE INDEX IX_Code ON Entries(Code)");
            Execute(q, "INSERT INTO Entries(Id,V,Code,Body) VALUES(1,'42',9,'Test')");
            Execute(q, "INSERT INTO Entries(Id,V,Code,Flag,Label) VALUES(2,'12345',8,1,'bad')");
            Execute(q, "CREATE TABLE Child (Seq int IDENTITY(5,2), RefId int, " +
                "CONSTRAINT FK_Ref FOREIGN KEY(RefId) REFERENCES Entries(Id))");
            Execute(q, "INSERT INTO Child(RefId) VALUES(1)");
        }
    }

    static void Alter(SqlCeCommand q)
    {
        Execute(q, "ALTER TABLE Entries ALTER COLUMN V nvarchar(20)");
        Check(q, "SELECT IS_NULLABLE FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Entries' AND COLUMN_NAME='V'", "YES");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN V int NOT NULL");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty DROP DEFAULT");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty DROP DEFAULT");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty bigint");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Qty SET DEFAULT (19)");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Flag int");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Body ntext");
        Execute(q, "ALTER TABLE Entries ALTER COLUMN Label nvarchar(80)");
        Execute(q, "ALTER TABLE Child ALTER COLUMN Seq bigint");
        Check(q, "SELECT V FROM Entries WHERE Id=2", 12345);
        Check(q, "SELECT Qty FROM Entries WHERE Id=1", 7L);
        Check(q, "SELECT Flag FROM Entries WHERE Id=2", 1);
        Check(q, "SELECT Body FROM Entries WHERE Id=1", "Test");
        Check(q, "SELECT Seq FROM Child WHERE RefId=1", 5L);
    }

    public static void Change(string path)
    {
        using (var db = new SqlCeConnection("Data Source=" + path))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Id int NULL", 25584);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Code bigint", 25119);
            Reject(q, "ALTER TABLE Child ALTER COLUMN RefId bigint", 25119);
            Reject(q, "ALTER TABLE Child ALTER COLUMN Seq SET DEFAULT 5", 25554);
            Reject(q, "ALTER TABLE Child ALTER COLUMN Seq int NULL", 25075);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Qty bigint", 25954);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Qty SET DEFAULT 9", 25158);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Flag bit NOT NULL", 25005);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Label int", 26306, -2147217900);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN V tinyint", 25901, -2147217900);
            Reject(q, "ALTER TABLE Entries ALTER COLUMN V image", 25947);
            using (var tx = db.BeginTransaction())
            using (var alter = new SqlCeCommand("", db, tx))
            {
                Reject(alter, "ALTER TABLE Entries ALTER COLUMN V nvarchar(3)", 25920);
                Check(alter, "SELECT V FROM Entries WHERE Id=2", "12345");
                Alter(alter);
                tx.Rollback();
            }
            Check(q, "SELECT V FROM Entries WHERE Id=2", "12345");
            Check(q, "SELECT Qty FROM Entries WHERE Id=1", 7);
            Check(q, "SELECT Seq FROM Child WHERE RefId=1", 5);
            using (var tx = db.BeginTransaction())
            using (var alter = new SqlCeCommand("", db, tx))
            {
                Alter(alter);
                tx.Commit(CommitMode.Immediate);
            }
        }
    }

    public static void Verify(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid altered file.");
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Reject(q, "ALTER TABLE Entries ALTER COLUMN Body nvarchar(20)", 25594);
            Check(q, "SELECT V FROM Entries WHERE Code=8", 12345);
            Check(q, "SELECT Body FROM Entries WHERE Code=9", "Test");
            Execute(q, "INSERT INTO Entries(Id,V,Code,Label,Body) VALUES(3,10,7,'longer than ten','after')");
            Check(q, "SELECT Label FROM Entries WHERE Id=3", "longer than ten");
            Check(q, "SELECT Body FROM Entries WHERE Id=3", "after");
            Check(q, "SELECT Qty FROM Entries WHERE Id=3", 19L);
            Execute(q, "INSERT INTO Child(RefId) VALUES(3)");
            Check(q, "SELECT Seq FROM Child WHERE RefId=3", 7L);
            Execute(q, "ALTER TABLE Entries DROP COLUMN V");
            Check(q, "SELECT Flag FROM Entries WHERE Id=2", 1);
            Check(q, "SELECT Code FROM Entries WHERE Id=1", 9);
            Check(q, "SELECT Qty FROM Entries WHERE Id=3", 19L);
            Execute(q, "ALTER TABLE Entries DROP COLUMN Body");
            Check(q, "SELECT Label FROM Entries WHERE Id=3", "longer than ten");
        }
    }
}
