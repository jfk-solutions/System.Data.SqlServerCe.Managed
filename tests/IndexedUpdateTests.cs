using System;
using System.Data;
using System.Data.SqlServerCe;

public static class IndexedUpdateTests
{
    static string Text(int id) { return id.ToString("D4") + new string('x', 60); }
    static string Connection(string path, bool encrypted)
    {
        return "Data Source=" + path + (encrypted ? ";Password=Updates123" : "");
    }

    public static void Create(string path, bool encrypted)
    {
        string cs = Connection(path, encrypted);
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "CREATE TABLE Entries (Id int PRIMARY KEY, Code bigint NOT NULL, Label nvarchar(3000))";
            q.ExecuteNonQuery();
            q.CommandText = "CREATE UNIQUE INDEX IXCode ON Entries(Code DESC)";
            q.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Entries VALUES (@id,@code,@text)";
                var id = q.Parameters.Add("@id", SqlDbType.Int);
                var code = q.Parameters.Add("@code", SqlDbType.BigInt);
                var label = q.Parameters.Add("@text", SqlDbType.NVarChar, 80);
                for (int i = 0; i < 2000; i++)
                {
                    id.Value = i;
                    code.Value = 9000000000L + i;
                    label.Value = Text(i);
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
        }
    }

    public static void Check(string path, bool encrypted, bool changed)
    {
        CheckRows(path, encrypted, changed, null);
    }

    public static void CheckRows(string path, bool encrypted, bool changed, bool? restored)
    {
        string cs = Connection(path, encrypted);
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Point update broke index.");
        using (var db = new SqlCeConnection(cs))
        using (var q = new SqlCeCommand("Entries", db) { CommandType = CommandType.TableDirect, IndexName = "IXCode" })
        {
            db.Open();
            using (var reader = q.ExecuteReader())
            {
                for (int i = 1999; i >= 0; i--)
                {
                    if (restored == false && (i == 1001 || i == 1002)) continue;
                    string label = restored.HasValue ? Text(i) : i == 1001 ? (changed ? "native" : "short") : i == 1002 ? new string('Q', 78) : Text(i);
                    if (!reader.Read() || reader.GetInt32(0) != i || reader.GetInt64(1) != 9000000000L + i ||
                        reader.GetString(2) != label) throw new Exception("Unexpected row " + i);
                }
                if (reader.Read()) throw new Exception("Extra row after update.");
            }
        }
    }

    public static void RestoreDeleted(string path, bool encrypted)
    {
        CheckRows(path, encrypted, false, false);
        using (var db = new SqlCeConnection(Connection(path, encrypted)))
        using (var q = new SqlCeCommand("INSERT INTO Entries VALUES (@id,@code,@text)", db))
        {
            db.Open();
            for (int i = 1001; i <= 1002; i++)
            {
                q.Parameters.Clear();
                q.Parameters.AddWithValue("@id", i);
                q.Parameters.AddWithValue("@code", 9000000000L + i);
                q.Parameters.AddWithValue("@text", Text(i));
                if (q.ExecuteNonQuery() != 1) throw new Exception("Could not reinsert deleted key.");
            }
        }
        CheckRows(path, encrypted, false, true);
    }

    public static void Change(string path, bool encrypted)
    {
        Check(path, encrypted, false);
        using (var db = new SqlCeConnection(Connection(path, encrypted)))
        using (var q = new SqlCeCommand("UPDATE Entries SET Label='native' WHERE Id=1001", db))
        {
            db.Open();
            if (q.ExecuteNonQuery() != 1) throw new Exception("Could not update compacted page.");
        }
    }
}
