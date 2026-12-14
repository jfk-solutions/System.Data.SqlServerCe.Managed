using System;
using System.Data;
using System.Data.SqlServerCe;

public static class DeepIndexTests
{
    static string Key(int id) { return id.ToString("D4") + new string('A', 224); }

    public static void Create(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "CREATE TABLE Deep (Id int, Label nvarchar(240))";
            q.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO Deep VALUES (@i,@s)";
                q.Parameters.Add("@i", SqlDbType.Int);
                q.Parameters.Add("@s", SqlDbType.NVarChar, 240);
                for (int i = 0; i < 222; i++)
                {
                    q.Parameters[0].Value = i;
                    q.Parameters[1].Value = Key(i);
                    q.ExecuteNonQuery();
                }
                tx.Commit();
            }
            q.Transaction = null;
            q.Parameters.Clear();
            q.CommandText = "CREATE INDEX IX ON Deep(Label)";
            q.ExecuteNonQuery();
            // Exercise the rightmost leaf and counts at multiple branch levels.
            q.CommandText = "INSERT INTO Deep VALUES (@i,@s)";
            q.Parameters.Add("@i", SqlDbType.Int);
            q.Parameters.Add("@s", SqlDbType.NVarChar, 240);
            for (int i = 222; i < 230; i++)
            {
                q.Parameters[0].Value = i;
                q.Parameters[1].Value = Key(i);
                q.ExecuteNonQuery();
            }
        }
        Check(path, 230);
    }

    public static void Check(string path, int count)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs))
            if (!engine.Verify(VerifyOption.Enhanced)) throw new Exception("Invalid deep index.");
        using (var db = new SqlCeConnection(cs))
        using (var q = new SqlCeCommand("Deep", db) { CommandType = CommandType.TableDirect, IndexName = "IX" })
        {
            db.Open();
            using (var r = q.ExecuteReader())
            {
                for (int i = 0; i < count; i++)
                    if (!r.Read() || r.GetInt32(0) != i || r.GetString(1) != Key(i))
                        throw new Exception("Unexpected indexed row " + i);
                if (r.Read()) throw new Exception("Extra indexed row.");
                for (int i = count - 1; i >= 0; i -= 7)
                    if (!r.Seek(DbSeekOptions.FirstEqual, Key(i)) || !r.Read() || r.GetInt32(0) != i)
                        throw new Exception("Failed deep seek " + i);
            }
            using (var r = q.ExecuteReader(CommandBehavior.SingleRow))
            {
                if (!r.HasRows || !r.Seek(DbSeekOptions.FirstEqual, Key(count - 2)) ||
                    !r.Read() || r.GetInt32(0) != count - 2 || r.Read())
                    throw new Exception("SingleRow must apply after the seek.");
                if (!r.Seek(DbSeekOptions.FirstEqual, Key(0)) || !r.Read() || r.GetInt32(0) != 0 || r.Read())
                    throw new Exception("SingleRow failed to restart.");
            }
            if (count < 200) return;
            q.SetRange(DbRangeOptions.Default, new object[] { Key(81) }, new object[] { Key(193) });
            using (var r = q.ExecuteReader())
            {
                for (int i = 81; i <= 193; i++)
                    if (!r.Read() || r.GetInt32(0) != i) throw new Exception("Incorrect deep range.");
                if (r.Read()) throw new Exception("Range exceeded.");
                if (!r.Seek(DbSeekOptions.FirstEqual, Key(182)) || !r.Read() || r.GetInt32(0) != 182 ||
                    r.Seek(DbSeekOptions.FirstEqual, Key(400)) || !r.Read() || r.GetInt32(0) != 183)
                    throw new Exception("A failed seek changed the range position.");
            }
        }
    }

    public static void Change(string path)
    {
        Check(path, 230);
        using (var db = new SqlCeConnection("Data Source=" + path))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "INSERT INTO Deep VALUES (230,@s)";
            q.Parameters.AddWithValue("@s", Key(230));
            q.ExecuteNonQuery();
        }
        Check(path, 231);
    }

    public static void Collapse(string path)
    {
        Check(path, 231);
        using (var db = new SqlCeConnection("Data Source=" + path))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "DELETE FROM Deep WHERE Id >= 3";
            if (q.ExecuteNonQuery() != 228) throw new Exception("Deep deletion failed.");
        }
        Check(path, 3);
    }
}
