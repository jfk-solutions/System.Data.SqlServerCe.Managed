using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// Shared with the CE 4 Framework runner.
public static class CommandPreparationTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Reject<T>(Action action) where T : Exception
    {
        try { action(); }
        catch (T) { return; }
        throw new Exception("Expected " + typeof(T).Name);
    }

    static void CheckRanges(SqlCeConnection db)
    {
        const string prefix = "SELECT Id, Label FROM Ranges WHERE Id ";
        using (var q = db.CreateCommand())
        {
            q.CommandText = "CREATE TABLE Ranges (Id int PRIMARY KEY, Label nvarchar(10))";
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO Ranges VALUES (1, 'one')";
            q.ExecuteNonQuery();
            q.CommandText = "INSERT INTO Ranges VALUES (2, 'two')";
            q.ExecuteNonQuery();
            q.CommandText = prefix + ">= 1 AND Id < 2";
            Check(Equals(q.ExecuteScalar(), 1), "Initial range.");
            q.CommandText = prefix + ">= 2 AND Id < 3";
            using (var r = q.ExecuteReader())
            {
                Check(r.GetName(1) == "Label" && r.GetFieldType(0) == typeof(int) &&
                    Equals(r.GetSchemaTable().Rows[1]["BaseColumnName"], "Label"), "Range metadata.");
                Check(r.Read() && r.GetInt32(0) == 2 && r.GetString(1) == "two" && !r.Read(), "Changed literals.");
            }
            q.CommandText = prefix + ">= @lo AND Id < @hi";
            var low = q.Parameters.Add("@lo", SqlDbType.Int);
            var high = q.Parameters.Add("@hi", SqlDbType.Int);
            low.Value = 1;
            high.Value = 2;
            q.Prepare();
            Check(Equals(q.ExecuteScalar(), 1), "Named bounds.");
            high.Value = DBNull.Value;
            Check(q.ExecuteScalar() == null, "NULL upper bound.");
            high.Value = 3;
            low.Value = 2;
            Check(Equals(q.ExecuteScalar(), 2), "Changed named bounds.");
            q.CommandText = prefix + ">= ? AND Id < ?";
            Check(Equals(q.ExecuteScalar(), 2), "Positional bounds.");
            low.Value = 1;
            high.Value = 2;
            Check(Equals(q.ExecuteScalar(), 1), "Position reset.");
            q.Parameters.Clear();
            q.CommandText = prefix + "> 1 AND Id <= 2";
            Check(Equals(q.ExecuteScalar(), 2), "Changed inclusivity.");
            q.CommandText = prefix + ">= 1 AND Id < 2";
            Check(Equals(q.ExecuteScalar(), 1), "Initial binding before DDL.");
            using (var ddl = db.CreateCommand())
            {
                ddl.CommandText = "DROP TABLE Ranges";
                ddl.ExecuteNonQuery();
                ddl.CommandText = "CREATE TABLE Ranges (Label nvarchar(10), Id bigint PRIMARY KEY)";
                ddl.ExecuteNonQuery();
                ddl.CommandText = "INSERT INTO Ranges VALUES ('new', 1)";
                ddl.ExecuteNonQuery();
            }
            using (var fresh = new SqlCeCommand(q.CommandText, db))
            using (var r = fresh.ExecuteReader())
                Check(r.GetFieldType(0) == typeof(long) && r.Read() && r.GetInt64(0) == 1 &&
                    r.GetString(1) == "new" && !r.Read(), "Stale range after table replacement.");
#if NET8_0_OR_GREATER
            // CE 4 can retain the dropped index on the original command.
            using (var r = q.ExecuteReader())
                Check(r.GetFieldType(0) == typeof(long) && r.Read() && r.GetInt64(0) == 1 &&
                    r.GetString(1) == "new" && !r.Read(), "Original command kept a stale binding.");
            q.CommandText = prefix + ">= 1 AND Id < Id";
            Check(q.ExecuteScalar() == null, "A column reference reused a constant bound.");
            q.CommandText = prefix + ">= 1 AND Id < 2; SELECT Id FROM Ranges";
            Reject<NotSupportedException>(() => q.ExecuteReader());
#endif
        }
    }

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = new SqlCeCommand())
            {
                Check(q.CommandText == "" && q.IndexName == null && q.CommandTimeout == 0 &&
                    q.CommandType == CommandType.Text && q.UpdatedRowSource == UpdateRowSource.Both, "Command defaults.");
                Reject<InvalidOperationException>(q.Prepare);
                q.Connection = db;
                Reject<InvalidOperationException>(q.Prepare);
                db.Open();
                CheckRanges(db);
                Check(!q.DesignTimeVisible, "Unexpected design-time visibility.");
                q.DesignTimeVisible = false;
                Reject<NotSupportedException>(() => q.DesignTimeVisible = true);
                var number = new SqlCeParameter("@n", SqlDbType.Decimal);
                number.Precision = 9;
                number.Scale = 4;
                System.Data.Common.DbParameter generic = number;
                IDbDataParameter parameter = number;
                generic.Precision = 8;
                generic.Scale = 3;
                parameter.Precision = 7;
                parameter.Scale = 2;
                Check(number.Precision == 9 && number.Scale == 4 && generic.Precision == 0 &&
                    generic.Scale == 0 && parameter.Precision == 0 && parameter.Scale == 0, "Parameter dispatch.");
                q.CommandTimeout = 0;
                Reject<ArgumentException>(() => q.CommandTimeout = 1);
                Reject<ArgumentException>(() => q.CommandTimeout = -1);
                Reject<ArgumentException>(() => q.CommandType = CommandType.StoredProcedure);
                Reject<ArgumentException>(() => q.UpdatedRowSource = (UpdateRowSource)17);
                q.CommandText = null;
                Check(q.CommandText == "", "Null command text.");
                q.Prepare();
                Reject<InvalidOperationException>(() => q.ExecuteScalar());
                q.CommandText = "SELECT @p, ?";
                q.Prepare();
                try { q.ExecuteScalar(); throw new Exception("Mixed parameters accepted."); }
                catch (SqlCeException error) { Check(error.NativeError == 25573, "Mixed parameters error."); }
                q.CommandText = "SELECT Id FROM Entries WHERE Id=@p";
                q.Prepare();
                using (var ddl = new SqlCeCommand("CREATE TABLE Entries (Id int PRIMARY KEY)", db))
                {
                    ddl.ExecuteNonQuery();
                    ddl.CommandText = "INSERT INTO Entries VALUES(1)";
                    ddl.ExecuteNonQuery();
                    ddl.CommandText = "INSERT INTO Entries VALUES(2)";
                    ddl.ExecuteNonQuery();
                }

                using (var tx = db.BeginTransaction())
                using (var source = new SqlCeCommand(commandText: "SELECT Id FROM Entries WHERE Id=@id",
                    connection: db, transaction: tx))
                {
                    source.UpdatedRowSource = UpdateRowSource.None;
                    source.Parameters.AddWithValue(parameterName: "@id", value: 1);
                    source.Prepare();
                    using (var clone = (SqlCeCommand)((ICloneable)source).Clone())
                    {
                        Check(clone.Connection == db && clone.Transaction == tx &&
                            clone.UpdatedRowSource == UpdateRowSource.None, "Clone context.");
                        clone.Parameters[0].Value = 2;
                        Check(Equals(clone.ExecuteScalar(), 2) && Equals(source.ExecuteScalar(), 1), "Clone parameters.");
                    }
                    source.Parameters.Clear();
                    var data = new byte[] { 1, 2 };
                    source.Parameters.AddWithValue("@b", data);
                    source.CommandType = CommandType.TableDirect;
                    source.CommandText = "Entries";
                    source.IndexName = "Dummy";
                    using (var clone = (SqlCeCommand)((ICloneable)source).Clone())
                    {
                        Check(clone.CommandType == CommandType.TableDirect && clone.IndexName == null &&
                            clone.CommandText == "Entries", "Clone index selection.");
                        Check(!ReferenceEquals(clone.Parameters[0].Value, data), "Shared binary parameter.");
                    }
                    tx.Rollback();
                }
                var p = q.Parameters.Add("@p", SqlDbType.Int);
                p.Value = 1;
                Check(Equals(q.ExecuteScalar(), 1), "First binding.");
                p.Value = 2;
                Check(Equals(q.ExecuteScalar(), 2), "Changed value.");
                q.Parameters.Clear();
                q.Parameters.AddWithValue("@p", 1);
                Check(Equals(q.ExecuteScalar(), 1), "Replaced parameter.");
                q.CommandText = "SELECT Id FROM Entries WHERE Id=?";
                q.Prepare();
                Check(Equals(q.ExecuteScalar(), 1), "First ordinal.");
                q.Parameters[0].Value = 2;
                Check(Equals(q.ExecuteScalar(), 2), "Reset ordinal.");
                q.Parameters.Clear();
                q.CommandType = CommandType.TableDirect;
                q.CommandText = "Entries";
                q.Prepare();
                using (var rows = q.ExecuteReader()) Check(rows.Read(), "Missing direct row.");
                q.CommandType = CommandType.Text;
                try { q.ExecuteScalar(); throw new Exception("Stale direct table command."); }
                catch (SqlCeException error) { Check(error.NativeError == 25618, "Invalid procedure error."); }
                q.CommandText = "SELECT Id FROM Entries WHERE Id=2";
                using (var reader = q.ExecuteReader())
                {
                    q.Prepare();
                    q.Dispose();
                    Check(reader.Read() && reader.GetInt32(0) == 2, "Disposal invalidated reader.");
                }
                Check(q.Connection == null && q.CommandText == "", "Command references retained.");
                Reject<ObjectDisposedException>(q.Prepare);
                Reject<ObjectDisposedException>(() => q.ExecuteScalar());
            }
        }
        finally { File.Delete(path); }
    }
}
