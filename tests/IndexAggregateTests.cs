using System;
using System.Data.SqlServerCe;
using System.IO;

// Shared by the .NET Framework CE 4 runner and the managed provider.
public static class IndexAggregateTests
{
    static void Check(SqlCeCommand q, string sql, params object[] expected)
    {
        q.CommandText = sql;
        using (var r = q.ExecuteReader())
        {
            if (!r.Read() || r.FieldCount != expected.Length) throw new Exception(sql);
            for (int i = 0; i < expected.Length; i++)
                if (!object.Equals(expected[i], r.GetValue(i)))
                    throw new Exception(sql + " column " + i + " returned " + r.GetValue(i));
            if (r.Read()) throw new Exception("Multiple rows for " + sql);
        }
    }

    static void Execute(SqlCeCommand q, string sql)
    {
        q.CommandText = sql;
        q.ExecuteNonQuery();
    }

    const string Summary = "SELECT COUNT(*), COUNT(x.Id), MIN(x.Id), MAX(x.Id), MIN(V), MAX(V) FROM Entries x";

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        try
        {
            using (var e = new SqlCeEngine(cs)) e.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                Execute(q, "CREATE TABLE Entries (Id bigint NOT NULL PRIMARY KEY, V int NOT NULL, N int)");
                Execute(q, "CREATE INDEX IXV ON Entries (V DESC, Id)");
                Execute(q, "CREATE INDEX IXN ON Entries (N)");
                Check(q, Summary, 0, 0, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
                using (var tx = db.BeginTransaction())
                {
                    q.Transaction = tx;
                    Execute(q, "INSERT INTO Entries VALUES(-99,77,NULL)");
                    Check(q, Summary, 1, 1, -99L, -99L, 77, 77);
                    Check(q, "SELECT COUNT(N), MIN(N), MAX(N) FROM Entries", 0, DBNull.Value, DBNull.Value);
                    tx.Rollback();
                }
                q.Transaction = null;
                Check(q, Summary, 0, 0, DBNull.Value, DBNull.Value, DBNull.Value, DBNull.Value);
                using (var tx = db.BeginTransaction())
                {
                    q.Transaction = tx;
                    q.CommandText = "INSERT INTO Entries VALUES(@i,@v,@n)";
                    var id = q.Parameters.AddWithValue("@i", 0L);
                    var v = q.Parameters.AddWithValue("@v", 0);
                    var n = q.Parameters.AddWithValue("@n", 0);
                    for (int i = 0; i < 2000; i++)
                    {
                        id.Value = (long)i - 1000;
                        v.Value = 500 - i / 2;
                        n.Value = i < 1000 ? (object)DBNull.Value : i;
                        q.ExecuteNonQuery();
                    }
                    q.Parameters.Clear();
                    Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
                    tx.Commit(CommitMode.Immediate);
                }
                q.Transaction = null;
                db.Close();
                db.Open();
                Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
#if NET8_0_OR_GREATER
                long before = GC.GetAllocatedBytesForCurrentThread();
                Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
                long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
                if (allocated > 128 * 1024) throw new Exception("Aggregate materialized heap: " + allocated);
#endif
                Check(q, "SELECT COUNT(N) FROM Entries", 1000);
                Check(q, "SELECT MIN(N) FROM Entries", 1000);
                Check(q, "SELECT MAX(N) FROM Entries", 1999);
                Check(q, Summary + " WHERE Id >= 998", 2, 2, 998L, 999L, -499, -499);
                Check(q, "SELECT COUNT(*), MAX(Id) FROM Entries WHERE Id = 0", 1, 0L);
                Check(q, "SELECT MAX(-Id), COUNT(NULL) FROM Entries", 1000L, 0);
                Check(q, "SELECT MAX(Id) FROM Entries HAVING COUNT(*)=2000", 999L);
                using (var tx = db.BeginTransaction())
                {
                    q.Transaction = tx;
                    Execute(q, "DELETE FROM Entries WHERE Id=999");
                    Execute(q, "UPDATE Entries SET V=700 WHERE Id=-1000");
                    Check(q, Summary, 1999, 1999, -1000L, 998L, -499, 700);
                    tx.Rollback();
                }
                q.Transaction = null;
                Check(q, Summary, 2000, 2000, -1000L, 999L, -499, 500);
            }
        }
        finally { File.Delete(path); }
    }
}
