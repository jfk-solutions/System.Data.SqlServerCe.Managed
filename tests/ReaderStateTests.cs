using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;
using System.Data.SqlTypes;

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

    static void CheckSchemaOnly(SqlCeConnection db)
    {
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand("", db, tx))
        {
            foreach (string text in new[] {
                "UPDATE Entries SET Id=9 WHERE Id=1",
                "UPDATE Entries SET Id=@newId WHERE Id=@oldId",
                "DELETE FROM Entries WHERE Id=?",
                "DELETE FROM Entries",
                "INSERT INTO Entries(Id) VALUES (1)",
                "INSERT INTO Entries(Id) VALUES (1/0)",
                "INSERT INTO Entries(Id) VALUES (@missing)",
                "INSERT INTO Entries(Id) SELECT Id FROM Entries",
                "CREATE TABLE Other (Id int)",
                "CREATE TABLE Entries (Id int)",
                "ALTER TABLE Entries ADD Extra int",
                "CREATE INDEX IX ON Entries (Id)",
                "DROP INDEX Entries.PK_Entries",
                "DROP TABLE Entries",
                "DROP TABLE Absent" })
            {
                q.CommandText = text;
                using (var r = q.ExecuteReader(CommandBehavior.SchemaOnly))
                    Check(r.FieldCount == 0 && r.RecordsAffected == -1 && r.GetSchemaTable() == null &&
                        !r.Read() && !r.NextResult(), "SchemaOnly executed " + text);
            }
            q.CommandText = "SELECT Id FROM Entries WHERE Id=@missing";
            using (var r = q.ExecuteReader(CommandBehavior.SchemaOnly))
                Check(!r.Read() && r.FieldCount == 1 && r.GetName(0) == "Id", "Unbound predicate.");
            Check(q.Parameters.Count == 0, "SchemaOnly changed command parameters.");
            q.CommandText = "UPDATE Entries SET Missing=9";
            try { q.ExecuteReader(CommandBehavior.SchemaOnly).Dispose(); throw new Exception("Invalid column accepted."); }
            catch (SqlCeException error) { if (error.NativeError != 25503) throw; }
            q.CommandText = "SELECT * FROM Entries ORDER BY Id";
            using (var r = q.ExecuteReader())
                Check(r.FieldCount == 1 && r.Read() && r.GetInt32(0) == 1 && r.Read() &&
                    r.GetInt32(0) == 2 && !r.Read(), "SchemaOnly changed table contents.");
            q.CommandText = "CREATE TABLE Other (Id int)";
            q.ExecuteNonQuery();
            q.CommandText = "CREATE INDEX IX ON Entries (Id)";
            q.ExecuteNonQuery();
            q.CommandText = "UPDATE Entries SET Id=3 WHERE Id=2";
            using (var r = q.ExecuteReader())
            {
                Check(!r.Read() && r.FieldCount == 0 && r.RecordsAffected == 1 &&
                    r.GetSchemaTable() == null, "DML reader metadata.");
                Throws<InvalidOperationException>(() => r.GetName(0));
            }
            tx.Rollback();
        }
    }

    static void CheckNull(IDataRecord row)
    {
        Check(row.IsDBNull(0), "Expected a null field.");
        Throws<SqlNullValueException>(() => row.GetBoolean(0));
        Throws<SqlNullValueException>(() => row.GetByte(0));
        Throws<SqlNullValueException>(() => row.GetDateTime(0));
        Throws<SqlNullValueException>(() => row.GetDecimal(0));
        Throws<SqlNullValueException>(() => row.GetDouble(0));
        Throws<SqlNullValueException>(() => row.GetFloat(0));
        Throws<SqlNullValueException>(() => row.GetGuid(0));
        Throws<SqlNullValueException>(() => row.GetInt16(0));
        Throws<SqlNullValueException>(() => row.GetInt32(0));
        Throws<SqlNullValueException>(() => row.GetInt64(0));
        Throws<SqlNullValueException>(() => row.GetString(0));
        Throws<NotSupportedException>(() => row.GetChar(0));
    }

    static void CheckTypedAccess(SqlCeCommand q)
    {
        q.CommandText = "CREATE TABLE NullableValues (V int, C nchar(1))";
        q.ExecuteNonQuery();
        q.CommandText = "INSERT INTO NullableValues VALUES (NULL, 'X')";
        q.ExecuteNonQuery();
        foreach (string text in new[] { "SELECT * FROM NullableValues", "SELECT * FROM NullableValues ORDER BY C", "NullableValues" })
        {
            q.CommandType = text == "NullableValues" ? CommandType.TableDirect : CommandType.Text;
            q.CommandText = text;
            using (var r = q.ExecuteReader())
            {
                Throws<NotSupportedException>(() => r.GetChar(-1));
                Throws<InvalidOperationException>(() => r.GetInt32(0));
                Check(r.Read(), "Missing nullable row.");
                CheckNull(r);
                Check(r.GetValue(0) == DBNull.Value && r.GetSqlInt32(0).IsNull && r.GetSqlString(0).IsNull, "SQL NULL accessors.");
                Throws<InvalidCastException>(() => r.GetInt32(1));
                Throws<NotSupportedException>(() => r.GetChar(1));
                Check(r.GetString(1) == "X", "Single character string.");
                r.Close();
                Throws<NotSupportedException>(() => r.GetChar(1));
            }
        }
        q.CommandType = CommandType.Text;
        q.CommandText = "SELECT * FROM NullableValues";
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable))
        {
            var record = rs.CreateRecord();
            CheckNull(record);
            Check(record.GetValue(0) == null, "Unset field.");
            record.SetValue(0, DBNull.Value);
            CheckNull(record);
            Throws<NotSupportedException>(() => { record.SetChar(1, 'Y'); return 0; });
            record.SetValue(1, 'Y');
            Check(record.GetString(1) == "Y", "Boxed character conversion.");
            Throws<NotSupportedException>(() => record.GetChar(1));
            Throws<NotSupportedException>(() => { rs.SetChar(1, 'Y'); return 0; });
            Check(rs.Read(), "Missing editable row.");
            CheckNull(rs);
            Throws<NotSupportedException>(() => { rs.SetChar(1, 'Y'); return 0; });
            Check(rs.GetString(1) == "X", "SetChar changed the field.");
            rs.SetInt32(0, 42);
            Check(rs.GetInt32(0) == 42, "Pending integer.");
            rs.SetValue(0, DBNull.Value);
            CheckNull(rs);
        }
    }

    static void CheckNames(SqlCeCommand q)
    {
        foreach (string order in new[] { "", " ORDER BY C" })
        {
            q.CommandText = "SELECT V, C AS v FROM NullableValues" + order;
            using (var r = q.ExecuteReader())
            {
                Check(r.GetOrdinal("V") == 0 && r.GetOrdinal("v") == 1, "Exact name before case folding.");
                Check(r.GetOrdinal("Ｖ") == 0, "Width fallback.");
                Throws<IndexOutOfRangeException>(() => r.GetOrdinal("C"));
                Throws<IndexOutOfRangeException>(() => r.GetOrdinal("\0" + "1"));
                Check(r.Read() && r["V"] == DBNull.Value && (string)r["v"] == "X", "Named access.");
            }
        }
        q.CommandText = "SELECT A.Id, B.Id FROM Entries A JOIN Entries B ON A.Id < B.Id";
        using (var r = q.ExecuteReader())
        {
            Throws<IndexOutOfRangeException>(() => r["A.Id"]);
            Check(r.GetName(0) == "Id" && r.GetName(1) == "Id" && r.Read() &&
                (int)r["Id"] == 1 && r.GetInt32(1) == 2, "Repeated join column.");
        }
        q.CommandText = "SELECT C AS [さ] FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetOrdinal("サ") == 0 && r.GetOrdinal("ｻ") == 0, "Kana and width fallback.");
        q.CommandText = "SELECT C AS [Ｖ], V FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetOrdinal("Ｖ") == 0 && r.GetOrdinal("v") == 1, "Case folding before width folding.");
        q.CommandText = "SELECT C AS V, V FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetOrdinal("V") == 0 && r.GetOrdinal("v") == 0 && r.Read() && (string)r["V"] == "X",
                "First duplicate field.");
        q.CommandText = "SELECT C AS Column1, 5, 6 FROM NullableValues";
        using (var r = q.ExecuteReader())
            Check(r.GetName(0) == "Column1" && r.GetName(1) == "Column1" && r.GetName(2) == "Column2" &&
                r.GetOrdinal("Column1") == 0 && r.Read() && r.GetInt32(1) == 5, "Generated names.");
        q.CommandText = "SELECT V, C AS v FROM NullableValues";
        using (var rs = q.ExecuteResultSet(ResultSetOptions.Updatable))
        {
            var record = rs.CreateRecord();
            Check(record.GetName(1) == "C" && record.GetOrdinal("v") == 1 && record.GetOrdinal("V") == 0,
                "Record base name and alias lookup.");
            Check(record.GetSqlMetaData(1).Name == "v" && rs.GetSqlMetaData(1).Name == "v", "Metadata labels.");
            Throws<IndexOutOfRangeException>(() => record.GetOrdinal("C"));
            record["v"] = "Y";
            Check(record.IsDBNull(0) && record.GetString(1) == "Y", "Named assignment.");
        }
        foreach (string alias in new[] { "v", "Ｖ", "V " })
        {
            q.CommandText = "SELECT V AS V, C AS [" + alias + "] FROM NullableValues";
            try { q.ExecuteReader().Dispose(); throw new Exception("Duplicate alias accepted."); }
            catch (SqlCeException e) { if (e.NativeError != 25523) throw; }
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
                CheckSchemaOnly(db);
                CheckTypedAccess(q);
                CheckNames(q);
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
                            CommandBehavior.KeyInfo, CommandBehavior.SingleRow, CommandBehavior.SequentialAccess,
                            (CommandBehavior)64 | CommandBehavior.SingleRow, (CommandBehavior)128 | CommandBehavior.SchemaOnly })
                            Inspect(q.ExecuteReader(mode), direct, empty || (mode & CommandBehavior.SchemaOnly) != 0,
                                (mode & CommandBehavior.SingleRow) != 0);
                        Inspect(q.ExecuteResultSet(ResultSetOptions.Scrollable), true, empty, false);
                        Inspect(q.ExecuteResultSet(ResultSetOptions.None), direct, empty, false);
                    }
                }
            }
        }
        finally { File.Delete(path); }
    }
}
