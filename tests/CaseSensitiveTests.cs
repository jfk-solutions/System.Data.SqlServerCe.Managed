using System;
using System.Data;
using System.Data.SqlServerCe;
using System.IO;

// Shared with the Microsoft CE 4 x86 client.
public static class CaseSensitiveTests
{
    static void Check(bool success, string message)
    {
        if (!success) throw new Exception(message);
    }

    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    public static void Create(string cs)
    {
        using (var engine = new SqlCeEngine(cs + ";Locale Identifier=1033;Case Sensitive=True"))
            engine.CreateDatabase();
        using (var db = new SqlCeConnection(cs))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Execute(q, "CREATE TABLE Names(Id int PRIMARY KEY, Label nvarchar(32) NOT NULL)");
            Execute(q, "CREATE UNIQUE INDEX IxNames ON Names(Label)");
            foreach (string value in new[] { "abc", "ABC", "aBc", "AbC", "caf\u00e9", "CAF\u00c9" })
            {
                q.CommandText = "SELECT COUNT(*) FROM Names";
                int id = Convert.ToInt32(q.ExecuteScalar());
                Execute(q, "INSERT Names VALUES (" + id + ",'" + value + "')");
            }
        }
        Verify(cs);
    }

    public static void Verify(string cs)
    {
        using (var engine = new SqlCeEngine(cs))
            Check(engine.Verify(VerifyOption.Enhanced), "Case-sensitive verification.");
        // The header determines comparisons even when the open option disagrees.
        using (var db = new SqlCeConnection(cs + ";Case Sensitive=False"))
        using (var q = db.CreateCommand())
        {
            db.Open();
            Check(db.GetDatabaseInfo().Exists(pair => pair.Key == "Case Sensitive" && pair.Value == "True"),
                "Case flag missing.");
            q.CommandText = "SELECT COUNT(*) FROM names WHERE label='abc'";
            Check(Equals(q.ExecuteScalar(), 1), "Case-sensitive equality or identifier resolution.");
            q.CommandText = "SELECT COUNT(*) FROM Names WHERE Label IN ('ABC','abc')";
            Check(Equals(q.ExecuteScalar(), 2), "Case-sensitive IN.");
            q.CommandText = "SELECT COUNT(*) FROM Names WHERE Label LIKE 'a%'";
            Check(Equals(q.ExecuteScalar(), 2), "Case-sensitive LIKE.");
            q.CommandText = "SELECT CHARINDEX('a','ABCabc'), CHARINDEX('b','ABCabc',2), REPLACE('ABCabc','a','_')";
            using (var r = q.ExecuteReader())
                Check(r.Read() && r.GetInt32(0) == 4 && r.GetInt32(1) == 5 && r.GetString(2) == "ABC_bc",
                    "Case-sensitive scalar functions.");
            foreach (string sql in new[] { "SELECT DISTINCT Label FROM Names ORDER BY Label",
                "SELECT Label FROM Names GROUP BY Label ORDER BY Label" })
            {
                q.CommandText = sql;
                using (var r = q.ExecuteReader())
                {
                    foreach (string value in new[] { "abc", "aBc", "AbC", "ABC", "caf\u00e9", "CAF\u00c9" })
                        Check(r.Read() && r.GetString(0) == value, "Case order in " + sql);
                    Check(!r.Read(), "Extra label.");
                }
            }
            using (var direct = new SqlCeCommand("Names", db) { CommandType = CommandType.TableDirect, IndexName = "IxNames" })
            using (var r = direct.ExecuteReader())
            {
                Check(r.Seek(DbSeekOptions.FirstEqual, "aBc") && r.Read() && r.GetInt32(0) == 2, "Mixed case seek.");
                Check(!r.Seek(DbSeekOptions.FirstEqual, "Abc"), "Incorrect case matched.");
                Check(r.Seek(DbSeekOptions.FirstEqual, "CAFE\u0301") && r.Read() && r.GetInt32(0) == 5, "Accent seek.");
            }
            using (var prefix = new SqlCeCommand("Names", db) { CommandType = CommandType.TableDirect, IndexName = "IxNames" })
            {
                prefix.SetRange(DbRangeOptions.Prefix, new object[] { "AB" }, null);
                using (var r = prefix.ExecuteReader())
                {
                    int count = 0;
                    while (r.Read()) count++;
                    Check(count == 4, "Prefix ranges should use primary weights.");
                }
            }
            try { Execute(q, "INSERT Names VALUES (9,'abc')"); throw new Exception("Duplicate case key."); }
            catch (SqlCeException e) { if (e.NativeError != 25016) throw; }
            q.CommandText = "UPDATE Names SET Label='Abc' WHERE Label='abc'";
            Check(q.ExecuteNonQuery() == 1, "Case-only update.");
            q.CommandText = "UPDATE Names SET Label='abc' WHERE Label='Abc'";
            Check(q.ExecuteNonQuery() == 1, "Case-only restore.");
            Execute(q, "CREATE TABLE Extra (Id int)");
            Execute(q, "DROP TABLE Extra");
        }
    }

    public static void Compact(string cs)
    {
        using (var engine = new SqlCeEngine(cs))
        {
            engine.Compact(null);
            Verify(cs);
            string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
            try
            {
                try
                {
                    engine.Compact("Data Source=" + path + ";Case Sensitive=False");
                    throw new Exception("Compact merged distinct case keys.");
                }
                catch (SqlCeException e) { if (e.NativeError != 25016) throw; }
            }
            finally { File.Delete(path); }
            Verify(cs);
        }
    }
}
