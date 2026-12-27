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
        CheckPartialReads();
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
            Check(reader.GetBytes(1, 0, null, 0, 0) == length, $"Image length mismatch at {length}.");
            if (length > 4080)
            {
                var chunk = new byte[7];
                long n = reader.GetBytes(1, 4078, chunk, 0, chunk.Length);
                Check(chunk.AsSpan(0, (int)n).SequenceEqual(bytes.AsSpan(4078, (int)n)), "Image slice across pages.");
            }
            Check(((byte[])reader[1]).SequenceEqual(bytes), $"Image mismatch at length {length}.");
            Check(length < 50000 ? reader.GetString(2) == new string('一', length) : reader.IsDBNull(2),
                "NText value mismatch.");
            Check(reader.GetString(3) == "ok", "Trailing variable column.");
        }
        Check(remaining.Count == 0, "Missing large value rows.");
    }

    static void CheckPartialReads()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string settings = "Data Source=" + path + ";Password=PartialReads";
        try
        {
            using var engine = new SqlCeEngine(settings);
            engine.CreateDatabase();
            using var db = new SqlCeConnection(settings);
            db.Open();
            using var command = db.CreateCommand();
            command.CommandText = "CREATE TABLE Parts (Id int NOT NULL, Picture image, Notes ntext)";
            command.ExecuteNonQuery();
            command.CommandText = "CREATE UNIQUE INDEX IXParts ON Parts(Id)";
            command.ExecuteNonQuery();
            byte[] data = Pattern(7000000);
            string text = new string('界', 2039) + "🌍" + new string('a', 500000);
            command.CommandText = "INSERT INTO Parts VALUES (1, @p, @t)";
            command.Parameters.AddWithValue("@p", data);
            command.Parameters.AddWithValue("@t", text);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
            command.CommandText = "INSERT INTO Parts VALUES (3, NULL, 'small')";
            command.ExecuteNonQuery();
            db.Close();
            db.Open();
            foreach (string mode in new[] { "scan", "lookup", "range", "indexed" })
            {
                bool indexed = mode == "indexed";
                command.CommandType = indexed ? CommandType.TableDirect : CommandType.Text;
                command.CommandText = mode switch
                {
                    "lookup" => "SELECT Id, Picture, Notes FROM Parts WHERE Id = @id",
                    "range" => "SELECT * FROM Parts WHERE Id BETWEEN 0 AND 3",
                    "indexed" => "Parts",
                    _ => "SELECT * FROM Parts"
                };
                command.Parameters.Clear();
                if (mode == "lookup") command.Parameters.AddWithValue("@id", 1);
                if (indexed) command.IndexName = "IXParts";
                var bytes = new byte[16];
                var chars = new char[16];
                long start = GC.GetAllocatedBytesForCurrentThread();
                using var reader = command.ExecuteReader();
                long opened = GC.GetAllocatedBytesForCurrentThread();
                Check(reader.Read() && !reader.IsDBNull(1) && !reader.IsDBNull(2), "Missing long fields.");
                Check(reader.GetBytes(1, 0, null, 0, 0) == data.Length &&
                    reader.GetChars(2, 0, null, 0, 0) == text.Length, "Partial field lengths.");
                foreach (int offset in new[] { 4080 * 1527 - 3, 4079, data.Length - 1, data.Length + 1 })
                {
                    int count = Math.Clamp(data.Length - offset, 0, 12);
                    Check(reader.GetBytes(1, offset, bytes, 2, 12) == count &&
                        (count == 0 || bytes.AsSpan(2, count).SequenceEqual(data.AsSpan(offset, count))),
                        "Partial binary read across page or map.");
                }
                foreach (int offset in new[] { 2040, 2039, 2038, text.Length - 1 })
                {
                    int count = offset == 2038 ? 12 : 1;
                    Check(reader.GetChars(2, offset, chars, 1, count) == count &&
                        chars.AsSpan(1, count).SequenceEqual(text.AsSpan(offset, count)), "Split UTF-16 pair.");
                }
                long end = GC.GetAllocatedBytesForCurrentThread();
                long allocated = end - start;
                Console.WriteLine($"Partial reads {mode}, allocated={allocated} bytes.");
                Check(end - opened < 800000, $"Partial field access allocated {end - opened} bytes.");
                Check(allocated < 1000000, $"Partial large value reads allocated {allocated} bytes.");
                Check(reader.GetString(2) == text && ((byte[])reader.GetValue(1)).AsSpan().SequenceEqual(data),
                    "Full value after partial reads.");
                if (mode != "lookup")
                    Check(reader.Read() && reader.IsDBNull(1) && reader.GetString(2) == "small",
                        "Inline and null fields after external fields.");
                Check(!reader.Read(), "Unexpected extra row.");
            }
            using var lookup = new SqlCeCommand("SELECT Id FROM Parts WHERE Id = @id", db);
            var id = lookup.Parameters.AddWithValue("@id", 1);
            long before = GC.GetAllocatedBytesForCurrentThread();
            Check(lookup.ExecuteScalar() is 1 && lookup.ExecuteScalar() is 1, "Projected key lookup.");
            long used = GC.GetAllocatedBytesForCurrentThread() - before;
            Check(used < 500000, $"Key-only lookups allocated {used} bytes.");
            id.Value = 2;
            Check(lookup.ExecuteScalar() == null, "Rebind cached key.");
            id.Value = 1;
            lookup.CommandText = "SELECT Notes FROM Parts WHERE Id = @id";
            Check((string?)lookup.ExecuteScalar() == text && (string?)lookup.ExecuteScalar() == text,
                "Deferred scalar text on initial and cached lookup.");
            lookup.CommandText = "SELECT Notes, Picture, Notes FROM Parts WHERE Id = @id";
            using (var projected = lookup.ExecuteReader(CommandBehavior.SequentialAccess))
            {
                Check(projected.Read() && projected.GetChars(0, 0, null, 0, 0) == text.Length &&
                    projected.GetBytes(1, 0, null, 0, 0) == data.Length && projected.GetString(2) == text,
                    "Reordered repeated fields without predicate column.");
            }
            lookup.CommandText = "SELECT Id FROM Parts WHERE Id = @id AND Notes IS NULL";
            Check(lookup.ExecuteScalar() == null, "Residual condition on long field.");
        }
        finally { File.Delete(path); }
    }
}
