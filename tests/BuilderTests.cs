using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;
using System.Text;

// Compiled against both providers.
public static class BuilderTests
{
    static void Capture(StringBuilder log, SqlCeCommand command)
    {
        log.AppendLine(command.CommandText);
        foreach (SqlCeParameter p in command.Parameters)
            log.AppendLine(string.Join("|", p.ParameterName, p.SourceColumn, p.SourceVersion,
                p.SourceColumnNullMapping, p.SqlDbType, p.Size, p.Precision, p.Scale, p.IsNullable, p.Value ?? "null"));
    }

    static void CheckConflict(SqlCeConnection db, ConflictOption option)
    {
        using (var a = new SqlCeDataAdapter("SELECT Id,Name,Stamp FROM Shapes", db))
        using (var c = new SqlCeCommandBuilder(a))
        using (var t = new DataTable())
        using (var q = db.CreateCommand())
        {
            c.ConflictOption = option;
            a.Fill(t);
            q.CommandText = "UPDATE Shapes SET Code=Code+1";
            q.ExecuteNonQuery();
            t.Rows[0]["Name"] = "second";
            try
            {
                if (a.Update(t) != 1 || option == ConflictOption.CompareRowVersion)
                    throw new Exception("Unexpected stale update result.");
            }
            catch (DBConcurrencyException)
            {
                if (option != ConflictOption.CompareRowVersion) throw;
            }
            q.CommandText = "SELECT Name FROM Shapes";
            if (!object.Equals(q.ExecuteScalar(), option == ConflictOption.CompareRowVersion ? "first" : "second"))
                throw new Exception("Unexpected value after stale update.");
        }
    }

    public static string Run()
    {
        using (var c = new SqlCeCommandBuilder())
        {
            c.QuotePrefix = "\"";
            try { c.QuoteIdentifier("a"); throw new Exception("Mismatched quotes accepted."); }
            catch (ArgumentException) { }
            try { c.UnquoteIdentifier("a"); throw new Exception("Mismatched quotes accepted."); }
            catch (ArgumentException) { }
            c.QuoteSuffix = "\"";
            if (c.QuoteIdentifier("a\"b") != "\"a\"\"b\"" || c.UnquoteIdentifier("\"a\"\"b\"") != "a\"b")
                throw new Exception("Incorrect quote escaping.");
        }
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        var cs = "Data Source=" + path;
        var log = new StringBuilder();
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Shapes (Id int IDENTITY PRIMARY KEY, Code smallint NOT NULL UNIQUE, " +
                    "Name nvarchar(10), Bin varbinary(20), Photo image, Details ntext, Stamp rowversion, Cost money, Price numeric(10,3))";
                q.ExecuteNonQuery();
                foreach (var sql in new[] { "SELECT * FROM Shapes", "SELECT Code AS C,Name FROM Shapes",
                    "SELECT Id,Name FROM Shapes", "SELECT Name FROM Shapes", "SELECT Id,Name AS [my name],Name AS Tag FROM Shapes" })
                foreach (var mode in new[] { -1, 0, 1, 2, 3 })
                foreach (var named in new[] { false, true })
                using (var a = new SqlCeDataAdapter(sql, db))
                using (var c = new SqlCeCommandBuilder(a))
                {
                    log.AppendLine(sql + "|" + mode + "|" + named);
                    try { if (mode != -1) c.ConflictOption = (ConflictOption)mode; }
                    catch (NotSupportedException) { if (mode != 1) throw; continue; }
                    catch (ArgumentOutOfRangeException) { if (mode != 0) throw; continue; }
                    if (mode == 0 || mode == 1 || (int)c.ConflictOption != (mode == -1 ? 1 : mode))
                        throw new Exception("Unexpected conflict option.");
                    Capture(log, (SqlCeCommand)c.GetInsertCommand(named));
                    try { Capture(log, (SqlCeCommand)c.GetUpdateCommand(named)); }
                    catch (InvalidOperationException) { log.AppendLine("No update"); }
                    try { Capture(log, (SqlCeCommand)c.GetDeleteCommand(named)); }
                    catch (InvalidOperationException) { log.AppendLine("No delete"); }
                }
                q.CommandText = "INSERT INTO Shapes(Code,Name) VALUES(1,'first')";
                q.ExecuteNonQuery();
                CheckConflict(db, ConflictOption.CompareRowVersion);
                CheckConflict(db, ConflictOption.OverwriteChanges);
            }
        }
        finally { File.Delete(path); }
        return log.ToString();
    }

    public static void Compare(string path)
    {
        if (File.ReadAllText(path) != Run()) throw new Exception("Command builder SQL or parameter mismatch.");
        Console.WriteLine("Matched CE command builder SQL and parameters.");
    }
}
