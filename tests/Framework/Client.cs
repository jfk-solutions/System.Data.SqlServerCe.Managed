using System;
using System.Data;
using System.Data.SqlServerCe;

// Compiled with the .NET Framework compiler and the original CE 4 reference only.
static class Client
{
    static int Main(string[] args)
    {
        if (Environment.Version.Major != 10) throw new Exception("Expected .NET 10.");
        string source = "Data Source=" + args[0];
        using (var old = new SqlCeConnection(source))
        {
            try { old.Open(); throw new Exception("Expected legacy database."); }
            catch (SqlCeInvalidDatabaseFormatException ex)
            {
                if (ex.NativeError != 25138) throw;
            }
        }
        using (var upgrade = new SqlCeEngine(source)) upgrade.Upgrade();

        string connectionString = "Data Source=" + args[1] + ";Password=ExampleOnly;Max Database Size=512";
        using (var engine = new SqlCeEngine(connectionString)) engine.CreateDatabase();
        var db = new SqlCeConnection(connectionString);
        try
        {
            db.Open();
            using (var create = db.CreateCommand())
            {
                create.CommandText = "CREATE TABLE Books (Id bigint PRIMARY KEY, Title nvarchar(60), Cover image)";
                create.ExecuteNonQuery();
            }
            using (var tx = db.BeginTransaction(IsolationLevel.ReadCommitted))
            using (var cmd = new SqlCeCommand("SELECT * FROM Books", db))
            {
                cmd.Transaction = tx;
                using (var rs = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
                {
                    var item = rs.CreateRecord();
                    if (item.FieldCount != 3) throw new Exception("Record shape.");
                    item.SetValue(0, 7L);
                    item.SetValue(1, "first");
                    item.SetValue(2, new byte[8192]);
                    rs.Insert(item);
                }
                cmd.CommandText = "SELECT Title FROM Books WHERE Id = @id";
                cmd.Parameters.Add(new SqlCeParameter("@id", SqlDbType.BigInt));
                cmd.Parameters["@id"].Value = 7L;
                using (var rs = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
                {
                    if (!rs.Read()) throw new Exception("Missing inserted record.");
                    rs.SetValue(0, "second");
                    rs.Update();
                }
                tx.Commit(CommitMode.Immediate);
            }
            using (var adapter = new SqlCeDataAdapter("SELECT Title, Cover FROM Books", db))
            {
                var result = new DataTable();
                if (adapter.Fill(result) != 1 || (string)result.Rows[0][0] != "second" ||
                    ((byte[])result.Rows[0][1]).Length != 8192) throw new Exception("Readback mismatch.");
            }
        }
        finally { db.Dispose(); }
        Console.WriteLine("Framework client passed on .NET " + Environment.Version + " with " +
            typeof(SqlCeConnection).Assembly.FullName);
        return 0;
    }
}
