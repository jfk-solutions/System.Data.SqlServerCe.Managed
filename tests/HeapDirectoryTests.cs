using System;
using System.Data.SqlServerCe;
using System.IO;

public static class HeapDirectoryTests
{
    public static void Create(string path, bool cleanup)
    {
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var cmd = db.CreateCommand())
            {
                db.Open();
                foreach (string sql in new[] {
                    "CREATE TABLE Scratch (Id int)",
                    "CREATE TABLE Events (Id int, Label nchar(1400))",
                    "INSERT INTO Events VALUES (1, 'First')",
                    "DROP TABLE Scratch" })
                {
                    cmd.CommandText = sql;
                    cmd.ExecuteNonQuery();
                }
                // Reset the allocation hint. The next row needs a separate
                // page and can reuse the released root below the first leaf.
                db.Close();
                db.Open();
                cmd.CommandText = "INSERT INTO Events VALUES (2, 'Second')";
                cmd.ExecuteNonQuery();
            }
            // The small unencrypted fixture has one two-leaf heap. Check
            // the packed 20-bit entries independently of the managed reader.
            byte[] image = File.ReadAllBytes(path);
            bool reused = false;
            for (int offset = 0; offset < image.Length; offset += 4096)
            {
                if (BitConverter.ToUInt32(image, offset + 4) >> 20 != 3 ||
                    BitConverter.ToInt32(image, offset + 16) != 2) continue;
                ulong directory = BitConverter.ToUInt64(image, offset + 24);
                ulong first = directory & 0xfffff, second = (directory >> 20) & 0xfffff;
                ulong tail = BitConverter.ToUInt64(image, offset + 120) & 0xfffff;
                if (first >= second) throw new Exception("Unsorted inline heap directory.");
                if (tail == first) reused = true;
            }
            if (!reused) throw new Exception("Expected a recycled page below the original leaf.");
            Check(path);
        }
        finally { if (cleanup) File.Delete(path); }
    }

    public static void Check(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid reused-page database.");
        using (var db = new SqlCeConnection(cs))
        using (var cmd = db.CreateCommand())
        {
            db.Open();
            cmd.CommandText = "SELECT Id, Label FROM Events";
            int seen = 0;
            using (var rows = cmd.ExecuteReader())
            while (rows.Read())
            {
                int id = rows.GetInt32(0);
                if ((id != 1 && id != 2) || (seen & id) != 0 ||
                    rows.GetString(1).TrimEnd() != (id == 1 ? "First" : "Second"))
                    throw new Exception("Invalid row on a reused page.");
                seen |= id;
            }
            if (seen != 3) throw new Exception("Missing row on a reused page.");
        }
    }
}
