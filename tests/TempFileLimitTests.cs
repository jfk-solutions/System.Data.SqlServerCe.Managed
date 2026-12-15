using System;
using System.Data.SqlServerCe;
using System.IO;

public static class TempFileLimitTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception("Temporary work table: " + message);
    }

    static void Seed(string cs)
    {
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            q.CommandText = "CREATE TABLE T (Id int PRIMARY KEY, V nvarchar(1500))";
            q.ExecuteNonQuery();
            using (var tx = db.BeginTransaction())
            {
                q.Transaction = tx;
                q.CommandText = "INSERT INTO T VALUES(@i,@v)";
                var id = q.Parameters.AddWithValue("@i", 1);
                var value = q.Parameters.AddWithValue("@v", new string('A', 1500));
                for (int i = 1; i <= 5600; i++)
                {
                    id.Value = i;
                    value.Value = (6000 - i).ToString("D5") + new string((char)(0x410 + i % 24), 1495);
                    q.ExecuteNonQuery();
                }
                tx.Commit(CommitMode.Immediate);
            }
        }
    }

    static void Read(SqlCeConnection db, string sql, int rows, int required)
    {
        int count = 0;
        using (var q = new SqlCeCommand(sql, db))
        {
            try
            {
                using (var r = q.ExecuteReader())
                    while (r.Read()) count++;
                Check(required == 0 && count == rows, sql + " count=" + count);
            }
            catch (SqlCeException e)
            {
                if (required == 0 || count != 0 || e.NativeError != 25104 || e.HResult != -2147467259 ||
                    e.Errors[0].NumericErrorParameters[0] != required) throw;
            }
        }
    }

    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path + ";Locale Identifier=1033;Max Buffer Size=1024";
        try
        {
            Seed(cs);
            Check(new FileInfo(path).Length > 16 * 1024 * 1024, "fixture should exceed work limit");
            using (var small = new SqlCeConnection(cs + ";Max Database Size=16"))
            {
                try { small.Open(); throw new Exception("Oversized database accepted."); }
                catch (SqlCeException e) { Check(e.NativeError == 25104, "database limit"); }
            }
            // Without a separate work file, CE uses space in the main database.
            using (var shared = new SqlCeConnection(cs + ";Max Database Size=24;Temp File Max Size=64"))
            {
                shared.Open();
                Read(shared, "SELECT Id FROM T ORDER BY V", 5600, 25);
                Read(shared, "SELECT * FROM T", 5600, 0);
            }
            using (var shared = new SqlCeConnection(cs + ";Max Database Size=64;Temp File Max Size=16"))
            {
                shared.Open();
                Read(shared, "SELECT Id FROM T ORDER BY V", 5600, 0);
                using (var peer = new SqlCeConnection(cs + ";Max Database Size=16"))
                {
                    peer.Open();
                    Read(peer, "SELECT Id FROM T ORDER BY V", 5600, 0);
                }
            }
            cs += ";Temp File Directory=" + Path.GetDirectoryName(path);
            foreach (int limit in new[] { 16, 17, 32 })
            using (var first = new SqlCeConnection(cs + ";Temp File Max Size=" + limit))
            using (var db = new SqlCeConnection(cs + ";SSCE:Temp File Max Size=" + (limit == 32 ? 16 : 32)))
            {
                first.Open();
                db.Open();
                int capacity = Math.Min(5600, limit * 256 - 4);
                Read(db, "SELECT Id FROM T WHERE Id<=" + capacity + " ORDER BY V", capacity, 0);
                if (limit == 17)
                {
                    Read(db, "SELECT Id FROM T WHERE Id<=4349 ORDER BY V", 4349, 18);
                    continue;
                }
                int error = limit == 16 ? 17 : 0;
                Read(db, "SELECT Id FROM T WHERE Id<=4093 ORDER BY V", 4093, error);
                Read(db, "SELECT DISTINCT V FROM T", 5600, error);
                Read(db, "SELECT V,COUNT(*) FROM T GROUP BY V", 5600, error);
                Read(db, "SELECT Id FROM T ORDER BY SUBSTRING(V,1,1008)", 5600, 0);
                Read(db, "SELECT Id FROM T ORDER BY SUBSTRING(V,1,1009)", 5600, error);
                Read(db, "SELECT V FROM T ORDER BY Id DESC", 5600, 0);
                Read(db, "SELECT * FROM T", 5600, 0);
            }
        }
        finally { File.Delete(path); }
    }
}
