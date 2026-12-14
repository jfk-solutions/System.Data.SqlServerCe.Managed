using System.Data;
using System.Data.SqlServerCe;

internal static class LargeValueTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    internal static void ReadNative()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "CursorPayloads.sdf"), path);
        try
        {
            using var connection = new SqlCeConnection("Data Source=" + path);
            connection.Open();
            using var query = new SqlCeCommand("SELECT * FROM Payloads", connection);
            using (var result = query.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                var remaining = new HashSet<long> { 0, 1, 16, 248, 249, 5000 };
                while (result.Read())
                {
                    long id = result.GetInt64(0);
                    Check(remaining.Remove(id) && result.GetBytes(1, 0, null, 0, 0) == id,
                        "Native cursor descriptor.");
                    if (id != 16) continue;
                    result.SetValue(1, Pattern(9500));
                    result.Update();
                }
                Check(remaining.Count == 0, "Missing cursor inserts.");
            }
            connection.Close();
            connection.Open();
            query.CommandText = "SELECT Payload FROM Payloads WHERE Id = 16";
            Check(((byte[])query.ExecuteScalar()!).SequenceEqual(Pattern(9500)), "Cursor payload replacement.");
        }
        finally { File.Delete(path); }
        ReadFixture("Payloads", [0, 1, 247, 248, 249, 4079, 4080, 4081, 12345]);
        ReadFixture("Indirect", [380000, 380001, 500000]);
    }

    static byte[] Pattern(int length)
    {
        var bytes = new byte[length];
        for (int i = 0; i < bytes.Length; i++) bytes[i] = (byte)(i * 31 + 17);
        return bytes;
    }

    internal static void Write(string path, bool cleanup)
    {
        foreach (bool create in new[] { false, true })
        {
            string target = path + (create ? ".large.sdf" : ".payloads.sdf");
            string settings = "Data Source=" + target + (create ? ";Password=RoundTrip123" : "");
            using var engine = new SqlCeEngine(settings);
            if (create) engine.CreateDatabase();
            else File.Copy(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Payloads.sdf"), target);
            try
            {
                using var db = new SqlCeConnection(settings);
                db.Open();
                using var command = db.CreateCommand();
                if (create)
                {
                    command.CommandText = "CREATE TABLE Payloads (Id bigint PRIMARY KEY, Payload image, Notes ntext, Label nvarchar(10))";
                    command.ExecuteNonQuery();
                }
                else
                {
                    command.CommandText = "DELETE FROM Payloads WHERE Id = 12345";
                    Check(command.ExecuteNonQuery() == 1, "Delete external pages.");
                    command.CommandText = "UPDATE Payloads SET Payload = @small, Notes = NULL WHERE Id = 4081";
                    command.Parameters.AddWithValue("@small", Pattern(248));
                    Check(command.ExecuteNonQuery() == 1, "Move to inline storage.");
                    command.Parameters.Clear();
                }
                int length = create ? 7000000 : 379441;
                using (var tx = db.BeginTransaction())
                {
                    command.Transaction = tx;
                    command.CommandText = "Payloads";
                    command.CommandType = CommandType.TableDirect;
                    using (var result = command.ExecuteResultSet(ResultSetOptions.Updatable))
                    {
                        var record = result.CreateRecord();
                        record.SetValues(new object[] { 77L, Pattern(length), new string('界', 4097), "new" });
                        result.Insert(record);
                    }
                    tx.Commit();
                }
                db.Close();
                Check(engine.Verify(), "Verify large values.");
                db.Open();
                command.Transaction = null;
                command.CommandType = CommandType.Text;
                command.CommandText = "ALTER TABLE Payloads ADD Marker bit, Caption nvarchar(32)";
                command.ExecuteNonQuery();
                command.CommandText = "SELECT Payload, Notes, Label FROM Payloads WHERE Id = 77";
                using (var reader = command.ExecuteReader())
                {
                    Check(reader.Read() && ((byte[])reader[0]).SequenceEqual(Pattern(length)) &&
                        reader.GetString(1) == new string('界', 4097) && reader.GetString(2) == "new",
                        "Large payload round trip.");
                }
                using (var tx = db.BeginTransaction())
                {
                    command.Transaction = tx;
                    command.CommandText = "DELETE FROM Payloads WHERE Id = 77";
                    Check(command.ExecuteNonQuery() == 1, "Remove indirect payload.");
                    tx.Rollback();
                }
            }
            finally { if (cleanup) File.Delete(target); }
        }
        Console.WriteLine("Large values passed inline, mapped and encrypted round trips.");
    }

    internal static void AfterNative(string path)
    {
        foreach (string suffix in new[] { ".large.sdf;Password=RoundTrip123", ".payloads.sdf" })
        {
            using var db = new SqlCeConnection("Data Source=" + path + suffix);
            db.Open();
            using var command = new SqlCeCommand("SELECT Notes FROM Payloads WHERE Id = 77", db);
            Check((string)command.ExecuteScalar()! == "native", "Native large value update.");
        }
    }

    static void ReadFixture(string name, int[] sizes)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", name + ".sdf");
        using var db = new SqlCeConnection("Data Source=" + path);
        db.Open();
        using var command = new SqlCeCommand("SELECT * FROM Payloads", db);
        using var reader = command.ExecuteReader(CommandBehavior.SequentialAccess);
        var schema = reader.GetSchemaTable();
        Check((bool)schema.Rows[1]["IsLong"] && (int)schema.Rows[1]["ColumnSize"] == 1073741823 &&
            (bool)schema.Rows[2]["IsLong"] && (int)schema.Rows[2]["ColumnSize"] == 536870911,
            "Large value metadata.");
        var remaining = sizes.ToHashSet();
        while (reader.Read())
        {
            int length = (int)reader.GetInt64(0);
            Check(remaining.Remove(length), "Unexpected large value row.");
            var bytes = new byte[length];
            for (int i = 0; i < Math.Min(length, 256); i++) bytes[i] = (byte)i;
            if (length > 0) bytes[^1] = 239;
            Check(reader.GetBytes(1, 0, null, 0, 0) == length && ((byte[])reader[1]).SequenceEqual(bytes),
                $"Image mismatch at length {length}.");
            if (length > 4080)
            {
                var chunk = new byte[7];
                long n = reader.GetBytes(1, 4078, chunk, 0, chunk.Length);
                Check(chunk.AsSpan(0, (int)n).SequenceEqual(bytes.AsSpan(4078, (int)n)), "Image slice across pages.");
            }
            Check(length < 50000 ? reader.GetString(2) == new string('一', length) : reader.IsDBNull(2),
                "NText value mismatch.");
            Check(reader.GetString(3) == "ok", "Trailing variable column.");
        }
        Check(remaining.Count == 0, "Missing large value rows.");
    }
}
