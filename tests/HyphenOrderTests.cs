using System;
using System.Data.SqlServerCe;
using System.IO;

public static class HyphenOrderTests
{
    static readonly string[] Labels = {
        "-", "--", "-A", "A", "A-", "A--", "A--B", "A-0", "A-10", "A-2",
        "A-A", "A-B", "A-B", "A B", "A.B", "A0", "AA", "AB", "B", "B-A"
    };

    // Repeat each label across enough rows to span multiple index leaves.
    const int Copies = 25;
    static readonly int Count = Labels.Length * Copies;

    static void Check(SqlCeConnection db)
    {
        foreach (bool reverse in new[] { false, true })
        {
            Check(db, reverse, false);
            Check(db, reverse, true);
        }
    }

    static void Check(SqlCeConnection db, bool reverse, bool tieBreaker)
    {
        string order = reverse ? " DESC" : " ASC";
        using (var command = new SqlCeCommand("SELECT Id, Label FROM Codes ORDER BY Label" + order + (tieBreaker ? ", Id" + order : ""), db))
        using (var rows = command.ExecuteReader())
        {
            var seen = new bool[Count];
            for (int i = 0; i < Count; i++)
            {
                int id = reverse ? Count - i - 1 : i;
                if (!rows.Read()) throw new Exception("Missing sorted row " + id);
                int actual = rows.GetInt32(0);
                if (actual < 0 || actual >= Count || seen[actual] ||
                    (tieBreaker && actual != id) || Labels[actual / Copies] != Labels[id / Copies] || rows.GetString(1) != Labels[id / Copies])
                    throw new Exception("Expected " + id + " but read " + rows.GetInt32(0) + " " + rows.GetString(1));
                seen[actual] = true;
            }
            if (rows.Read()) throw new Exception("Extra sorted row.");
        }
    }

    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Locale Identifier=1033";
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                using (var cmd = new SqlCeCommand("CREATE TABLE Codes (Id int NOT NULL, Label nvarchar(32) NOT NULL)", db))
                {
                    cmd.ExecuteNonQuery();
                    cmd.CommandText = "INSERT INTO Codes (Id, Label) VALUES (@i, @s)";
                    var id = cmd.Parameters.AddWithValue("@i", 0);
                    var label = cmd.Parameters.Add("@s", System.Data.SqlDbType.NVarChar, 32);
                    for (int i = 0; i < Count; i++)
                    {
                        int n = (i * 173) % Count;
                        id.Value = n;
                        label.Value = Labels[n / Copies];
                        cmd.ExecuteNonQuery();
                    }
                }
                Check(db);
                using (var index = new SqlCeCommand("CREATE INDEX CodesByLabel ON Codes (Label, Id)", db))
                    index.ExecuteNonQuery();
            }
            using (var db = new SqlCeConnection(cs))
            {
                db.Open();
                Check(db);
            }
        }
        finally { File.Delete(path); }
    }
}
