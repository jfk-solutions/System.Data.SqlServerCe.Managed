using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

public static class LargeParameterTests
{
    static object Payload(bool text, int length, int seed)
    {
        if (length < 0) return DBNull.Value;
        if (text)
        {
            var chars = new char[length];
            for (int i = 0; i < length; i++) chars[i] = (char)(0x400 + (i * 17 + seed) % 521);
            return new string(chars);
        }
        var bytes = new byte[length];
        for (int i = 0; i < length; i++) bytes[i] = (byte)(i * 31 + seed);
        return bytes;
    }

    static void Check(SqlCeConnection db, bool text, int[] lengths, int size, int seed)
    {
        using (var cmd = new SqlCeCommand("SELECT Id, V FROM Payloads ORDER BY Id", db))
        using (var rows = cmd.ExecuteReader())
        {
            for (int i = 0; i < lengths.Length; i++)
            {
                int length = lengths[i];
                if (size > 0) length = Math.Min(size, length);
                string context = (text ? "NText" : "Image") + " size " + size + " input " + lengths[i] + " seed " + seed;
                if (!rows.Read() || rows.GetInt32(0) != i) throw new Exception("Missing " + context);
                if (length < 0)
                {
                    if (!rows.IsDBNull(1)) throw new Exception("Expected NULL for " + context);
                    continue;
                }
                var expected = Payload(text, length, seed);
                if (text)
                {
                    string value = rows.GetString(1);
                    if (value != (string)expected) throw new Exception(context + " read " + value.Length + " characters.");
                }
                else
                {
                    var value = (byte[])rows.GetValue(1);
                    if (value.Length != length) throw new Exception(context + " read " + value.Length + " bytes.");
                    for (int j = 0; j < length; j++)
                        if (value[j] != ((byte[])expected)[j]) throw new Exception(context + " differs at " + j);
                }
            }
            if (rows.Read()) throw new Exception("Unexpected payload.");
        }
    }

    // SQL UPDATE can retain the original length from the cursor descriptor.
    // Test growth and shrinkage both within and across storage layouts.
    static readonly int[] Before = { 848, 4500, 846, 854 };
    static readonly int[] After = { 1092, 1092, 4600, 95 };

    public static void CreateCursorUpdates(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var cmd = db.CreateCommand())
        {
            db.Open();
            cmd.CommandText = "CREATE TABLE Payloads (Id int, V image)";
            cmd.ExecuteNonQuery();
            cmd.CommandText = "SELECT * FROM Payloads";
            using (var cursor = cmd.ExecuteResultSet(ResultSetOptions.Updatable))
            {
                for (int i = 0; i < Before.Length; i++)
                {
                    var row = cursor.CreateRecord();
                    row.SetInt32(0, i);
                    row.SetValue(1, Payload(false, Before[i], 0));
                    cursor.Insert(row);
                }
            }
            cmd.CommandText = "UPDATE Payloads SET V = @v WHERE Id = @id";
            for (int i = 0; i < After.Length; i++)
            {
                cmd.Parameters.Clear();
                cmd.Parameters.AddWithValue("@v", Payload(false, After[i], 1));
                cmd.Parameters.AddWithValue("@id", i);
                if (cmd.ExecuteNonQuery() != 1) throw new Exception("Expected one cursor payload change.");
            }
        }
        CheckCursorUpdates(path);
    }

    public static void CheckCursorUpdates(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Cursor payload verification failed.");
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            Check(db, false, After, 0, 1);
        }
    }

    public static void Verify(bool text, int size)
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using (var create = new SqlCeCommand("CREATE TABLE Payloads (Id int PRIMARY KEY, V " +
                    (text ? "ntext" : "image") + ")", db)) create.ExecuteNonQuery();
                int[] lengths = { -1, 0, 1, 123, 124, 125, 247, 248, 249, 3999, 4000, 4001, 7999, 8000, 8001, 16385 };
                for (int pass = 0; pass < 3; pass++)
                {
                    if (pass == 1) Array.Reverse(lengths);
                    using (var tx = db.BeginTransaction())
                    using (var cmd = new SqlCeCommand(pass == 0 ? "INSERT INTO Payloads VALUES (@id, @v)" :
                        "UPDATE Payloads SET V = @v WHERE Id = @id", db, tx))
                    {
                        var id = cmd.Parameters.Add("@id", SqlDbType.Int);
                        var value = cmd.Parameters.Add("@v", text ? SqlDbType.NText : SqlDbType.Image);
                        value.Size = size;
                        for (int i = 0; i < lengths.Length; i++)
                        {
                            id.Value = i;
                            value.Value = Payload(text, lengths[i], pass);
                            if (cmd.ExecuteNonQuery() != 1) throw new Exception("Unexpected affected row count.");
                        }
                        if (pass == 2) tx.Rollback();
                        else tx.Commit(CommitMode.Immediate);
                    }
                    db.Close();
                    db.Open();
                    Check(db, text, lengths, size, Math.Min(pass, 1));
                }
            }
        }
        finally { File.Delete(path); }
    }
}
