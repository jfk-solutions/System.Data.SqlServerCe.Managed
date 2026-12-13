using System.Data;
using System.Data.SqlServerCe;

static void Check(bool success, string message)
{
    if (!success) throw new Exception(message);
}

Contract.Compare(args is ["--contract"]);
if (args is ["--contract"]) return;

var fixture = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Items.sdf");
string path = args.Length == 0 ? Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf") : args[0];
File.Copy(fixture, path);
try
{
    using var connection = new SqlCeConnection("Data Source=" + path);
    connection.Open();
    using var cmd = connection.CreateCommand();
    cmd.CommandText = "SELECT * FROM [Items]";
    using (SqlCeDataReader reader = cmd.ExecuteReader())
    {
        Check(reader.Read() && reader.GetInt32(0) == 42 && reader.GetString(1) == "hello" &&
            reader.GetInt32(2) == 13 && reader.GetString(3) == "東京", "Native row mismatch.");
        Check(reader.Read() && (string)reader["Name"] == "Grüße" && reader.IsDBNull(2) &&
            reader.IsDBNull(3) && !reader.Read(), "Native null mismatch.");
    }

    cmd.CommandText = "INSERT INTO Items (Id, Name, Qty, Extra) VALUES (@id, @name, 7, 'abc')";
    cmd.Parameters.Add("@id", SqlDbType.Int).Value = 6;
    cmd.Parameters.AddWithValue("@name", "世界");
    Check(cmd.ExecuteNonQuery() == 1, "Insert failed.");
    cmd.CommandText = "UPDATE Items SET Name=N'O''Brien', Qty=NULL WHERE Id=42";
    Check(cmd.ExecuteNonQuery() == 1, "Update failed.");
    using (var tx = connection.BeginTransaction())
    {
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM Items WHERE Id = 5";
        Check(cmd.ExecuteNonQuery() == 1, "Delete failed.");
        cmd.CommandText = "SELECT COUNT(*) FROM Items";
        Check((int)cmd.ExecuteScalar()! == 2, "Uncommitted changes missing.");
        tx.Rollback();
    }
    cmd.Transaction = null;
    Check((int)cmd.ExecuteScalar()! == 3, "Rollback failed.");
    using (var tx = connection.BeginTransaction())
    {
        cmd.Transaction = tx;
        cmd.CommandText = "DELETE FROM Items WHERE Id = 5";
        Check(cmd.ExecuteNonQuery() == 1, "Delete failed.");
        tx.Commit();
    }
    cmd.Transaction = null;
    cmd.CommandText = "DELETE FROM Items WHERE Id = 6 OR Id = 42";
    try { cmd.ExecuteNonQuery(); throw new Exception("Unsupported statement accepted."); }
    catch (NotSupportedException) { }
    connection.Close();
    connection.Open();
    cmd.CommandText = "SELECT COUNT(*) FROM Items";
    Check((int)cmd.ExecuteScalar()! == 2, "Commit failed.");
    cmd.CommandText = "SELECT Name FROM Items WHERE Id=@id";
    Check((string)cmd.ExecuteScalar()! == "世界", "Insert lost.");
    cmd.Parameters["@id"].Value = 42;
    Check((string)cmd.ExecuteScalar()! == "O'Brien", "Update lost.");
    Console.WriteLine("Native reads, managed DML, commit, rollback and reopen passed.");
}
finally
{
    if (args.Length == 0) File.Delete(path);
}
