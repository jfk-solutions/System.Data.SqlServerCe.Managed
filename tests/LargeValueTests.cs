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
        ReadFixture("Payloads", [0, 1, 247, 248, 249, 4079, 4080, 4081, 12345]);
        ReadFixture("Indirect", [380000, 380001, 500000]);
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
