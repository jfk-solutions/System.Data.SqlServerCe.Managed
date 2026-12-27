using System;
using System.Data.SqlServerCe;
using System.IO;

// Run the same reader calls with both providers. A negative expected
// value identifies the native error on that particular Read call.
public static class SliceFilterTests
{
    const string Slice = "SUBSTRING(Picture,1,Flag)=0x11";
    const int BadLength = -25922;
    const int End = 0;

    static void Check(SqlCeCommand q, string filter, params int[] expected)
    {
        q.CommandText = "SELECT Id FROM Parts WHERE " + filter;
        using (var r = q.ExecuteReader())
        {
            foreach (int value in expected)
            {
                int actual;
                try { actual = r.Read() ? r.GetInt32(0) : End; }
                catch (SqlCeException e)
                {
                    if (e.HResult != -2147217900) throw;
                    actual = -e.NativeError;
                }
                if (actual != value)
                    throw new Exception(filter + " expected " + value + " but got " + actual);
            }
        }
    }

    public static void Run()
    {
        string path = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".sdf");
        string cs = "Data Source=" + path;
        try
        {
            using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Parts (Id int NOT NULL, Picture image, Flag int)";
                q.ExecuteNonQuery();
                byte[] data = new byte[9000];
                data[0] = 17;
                q.Parameters.AddWithValue("@p", data);
                foreach (int id in new[] { 2, 1, 3 })
                {
                    q.CommandText = "INSERT INTO Parts VALUES (" + id + ",@p,-1)";
                    q.ExecuteNonQuery();
                }
                q.Parameters.Clear();
                Check(q, Slice + " AND Id=1", BadLength, End);
                Check(q, "Id=1 AND " + Slice, BadLength, BadLength, BadLength, End);
                Check(q, Slice + " AND Id=-2", BadLength, BadLength, BadLength, End);
                Check(q, Slice + " AND Id=1+1", BadLength, BadLength, BadLength, End);
                Check(q, Slice + " OR Id=2", 2, BadLength, BadLength, End);
                Check(q, "Id=2 OR " + Slice, BadLength, BadLength, BadLength, End);
                foreach (string direction in new[] { "ASC", "DESC" })
                {
                    q.CommandText = "CREATE UNIQUE INDEX IXParts ON Parts(Id " + direction + ")";
                    q.ExecuteNonQuery();
                    string forward = " ORDER BY Id " + direction;
                    string backward = " ORDER BY Id " + (direction == "ASC" ? "DESC" : "ASC");
                    int last = direction == "ASC" ? 3 : 1;
                    Check(q, Slice + forward, BadLength, BadLength, BadLength, End);
                    Check(q, Slice + backward, BadLength, BadLength, BadLength, BadLength);
                    Check(q, Slice + " OR Id=" + last + backward, last, BadLength, BadLength, End);
                    Check(q, Slice + " AND Id>1", BadLength, BadLength, End);
                    Check(q, Slice + " AND Id IN (1,3)", BadLength, BadLength, End);
                    Check(q, "Id=1 AND " + Slice, BadLength, End);
                    q.CommandText = "DROP INDEX Parts.IXParts";
                    q.ExecuteNonQuery();
                }
            }
        }
        finally { File.Delete(path); }
    }
}
