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
