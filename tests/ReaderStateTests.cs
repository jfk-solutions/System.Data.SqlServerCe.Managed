using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// Shared between the Windows CE reference and the managed provider.
public static class ReaderStateTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Throws<T>(Func<object> operation) where T : Exception
    {
        try { operation(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    static void Inspect(SqlCeDataReader reader, bool scroll, bool empty, bool single)
    {
        using (reader)
        {
            Check(reader.FieldCount > 0 && reader.GetOrdinal("id") == 0, "Reader metadata.");
            Throws<IndexOutOfRangeException>(() => reader.GetOrdinal("UnknownColumn"));
            Throws<InvalidOperationException>(() => reader.GetValue(0));
            if (scroll) Check(reader.HasRows != empty, "Initial HasRows.");
            else Throws<InvalidOperationException>(() => reader.HasRows);
            if (empty) Check(!reader.Read(), "Unexpected row.");
            else
            {
                Check(reader.Read() && reader.GetInt32(0) == 1, "First row.");
                Check(!reader.NextResult() && reader.GetInt32(0) == 1, "NextResult changed position.");
                if (scroll)
                {
                    Check(reader.HasRows, "Unexpected empty cursor.");
                    Throws<InvalidOperationException>(() => reader.GetValue(0));
                    Check(reader.Read() && reader.GetInt32(0) == 1, "HasRows did not rewind.");
                }
                else
                {
                    Throws<InvalidOperationException>(() => reader.HasRows);
                    Check(reader.GetInt32(0) == 1, "HasRows moved a forward reader.");
                }
                if (!single) Check(reader.Read() && reader.GetInt32(0) == 2, "Second row.");
                Check(!reader.Read() && !reader.Read(), "Unexpected third row.");
                if (single) Check(reader.GetInt32(0) == 1, "SingleRow discarded its value.");
                else Throws<InvalidOperationException>(() => reader.GetInt32(0));
            }
            reader.Close();
            Check(reader.IsClosed && !reader.NextResult() && reader.Depth == 0, "Closed reader state.");
            Throws<InvalidOperationException>(() => reader.Read());
            Throws<InvalidOperationException>(() => reader.HasRows);
            Throws<InvalidOperationException>(() => reader.GetDataTypeName(0));
            Throws<InvalidOperationException>(() => reader.GetSchemaTable());
        }
    }

    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                foreach (string sql in new[] {
                    "CREATE TABLE Entries (Id int NOT NULL, CONSTRAINT PK_Entries PRIMARY KEY (Id))",
                    "INSERT INTO Entries VALUES (1)", "INSERT INTO Entries VALUES (2)" })
                {
                    q.CommandText = sql;
                    q.ExecuteNonQuery();
                }
                foreach (string text in new[] { "SELECT Id FROM Entries", "SELECT Id FROM Entries ORDER BY Id",
                    "SELECT Id FROM Entries WHERE Id<0", "Entries" })
                {
                    bool direct = text == "Entries";
                    bool empty = text.Contains("WHERE");
                    q.CommandText = text;
                    q.CommandType = direct ? CommandType.TableDirect : CommandType.Text;
                    foreach (var index in direct ? new[] { "", "PK_Entries" } : new[] { "" })
                    {
                        if (index != "") q.IndexName = index;
                        foreach (var mode in new[] { CommandBehavior.Default, CommandBehavior.SchemaOnly,
                            CommandBehavior.KeyInfo, CommandBehavior.SingleRow, CommandBehavior.SequentialAccess })
                            Inspect(q.ExecuteReader(mode), direct, empty || mode == CommandBehavior.SchemaOnly,
                                mode == CommandBehavior.SingleRow);
                        Inspect(q.ExecuteResultSet(ResultSetOptions.Scrollable), true, empty, false);
                        Inspect(q.ExecuteResultSet(ResultSetOptions.None), direct, empty, false);
                    }
                }
            }
        }
        finally { File.Delete(path); }
    }
}
