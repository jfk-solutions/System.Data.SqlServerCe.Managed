using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// The same catalog and row checks run against both providers.
public static class DdlTransactionTests
{
    static void Check(SqlCeCommand command, string sql, int expected)
    {
        command.CommandText = sql;
        var actual = command.ExecuteScalar();
        if (!Equals(expected, actual)) throw new Exception(sql + " expected " + expected + " got " + actual);
    }

    static void Execute(SqlCeCommand command, string sql)
    {
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    static void CheckSchema(SqlCeCommand command, bool changed)
    {
        Check(command, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='Scratch'", changed ? 1 : 0);
        Check(command, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME='Archived'", changed ? 0 : 1);
        Check(command, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.COLUMNS WHERE TABLE_NAME='Entries' AND COLUMN_NAME='Extra'", changed ? 1 : 0);
        Check(command, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME='Entries' AND INDEX_NAME='IX_Old'", changed ? 0 : 1);
        Check(command, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME='Entries' AND INDEX_NAME='UX_New'", changed ? 1 : 0);
        Check(command, "SELECT COUNT(*) FROM INFORMATION_SCHEMA.INDEXES WHERE TABLE_NAME='Entries' AND INDEX_NAME='IX_Extra'", changed ? 1 : 0);
        Check(command, "SELECT Qty FROM Entries WHERE Id=1", changed ? 9 : 5);
        if (changed)
        {
            Check(command, "SELECT Extra FROM Entries WHERE Id=1", 42);
            Check(command, "SELECT Id FROM Scratch", 3);
        }
        else Check(command, "SELECT Id FROM Archived", 7);
    }

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using (var q = db.CreateCommand())
                {
                    Execute(q, "CREATE TABLE Entries (Id int PRIMARY KEY, Qty int)");
                    Execute(q, "INSERT INTO Entries VALUES(1,5)");
                    Execute(q, "CREATE INDEX IX_Old ON Entries(Qty)");
                    Execute(q, "CREATE TABLE Archived (Id int)");
                    Execute(q, "INSERT INTO Archived VALUES(7)");
                }
                db.Close();
                db.Open();
                foreach (var completion in new[] { "rollback", "dispose", "commit" })
                {
                    using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
                    using (var q = new SqlCeCommand("", db, tx))
                    {
                        Execute(q, "CREATE TABLE Scratch (Id int)");
                        Execute(q, "INSERT INTO Scratch VALUES(3)");
                        Execute(q, "DROP TABLE Archived");
                        Execute(q, "DROP INDEX Entries.IX_Old");
                        Execute(q, "ALTER TABLE Entries ADD Extra int DEFAULT 42");
                        Execute(q, "UPDATE Entries SET Qty=9 WHERE Id=1");
                        Execute(q, "CREATE UNIQUE INDEX UX_New ON Entries(Qty)");
                        Execute(q, "CREATE INDEX IX_Extra ON Entries(Extra)");
                        CheckSchema(q, true);
                        if (completion == "rollback") tx.Rollback();
                        if (completion == "commit") tx.Commit(CommitMode.Immediate);
                    }
                    using (var q = db.CreateCommand()) CheckSchema(q, completion == "commit");
                    db.Close();
                    db.Open();
                    using (var q = db.CreateCommand()) CheckSchema(q, completion == "commit");
                }
            }
        }
        finally { File.Delete(path); }
    }
}
