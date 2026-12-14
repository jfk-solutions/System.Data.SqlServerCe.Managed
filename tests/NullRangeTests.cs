using System;
using System.Data;
using System.Data.SqlServerCe;

public static class NullRangeTests
{
    static void Check(SqlCeConnection db, string index, DbRangeOptions flags, object[] start,
        string expected, object seek, int first, int last)
    {
        using (var q = new SqlCeCommand("Steps", db) { CommandType = CommandType.TableDirect, IndexName = index })
        {
            q.SetRange(flags | DbRangeOptions.ExcludeNulls, start.Length == 0 ? null : start, null);
            using (var r = q.ExecuteReader())
            {
                string rows = "";
                while (r.Read()) rows += r.GetInt32(0);
                if (rows != expected) throw new Exception(index + " range " + rows + " expected " + expected);
                foreach (var mode in new[] { DbSeekOptions.FirstEqual, DbSeekOptions.LastEqual })
                {
                    int id = r.Seek(mode, seek) && r.Read() ? r.GetInt32(0) : -1;
                    if (id != (mode == DbSeekOptions.FirstEqual ? first : last))
                        throw new Exception(index + " unexpected " + mode + " " + id);
                }
            }
        }
    }

    public static void Run(string path)
    {
        string cs = "Data Source=" + path;
        using (var engine = new SqlCeEngine(cs)) engine.CreateDatabase();
        try
        {
            using (var db = new SqlCeConnection(cs))
            using (var q = db.CreateCommand())
            {
                db.Open();
                q.CommandText = "CREATE TABLE Steps (Id int, K int, V int)";
                q.ExecuteNonQuery();
                foreach (string row in new[] { "1,NULL,NULL", "2,NULL,2", "3,1,NULL", "4,1,1", "5,2,NULL", "6,2,2", "7,3,3" })
                {
                    q.CommandText = "INSERT INTO Steps VALUES (" + row + ")";
                    q.ExecuteNonQuery();
                }
                foreach (string index in new[] { "IX ON Steps(K,V)", "Rev ON Steps(K DESC,V DESC)", "Leading ON Steps(K)" })
                {
                    q.CommandText = "CREATE INDEX " + index;
                    q.ExecuteNonQuery();
                }
                var one = new object[] { 1 };
                Check(db, "IX", DbRangeOptions.Default, new object[0], "34567", DBNull.Value, 1, 2);
                Check(db, "IX", DbRangeOptions.Match, one, "4", 1, -1, 4);
                Check(db, "IX", DbRangeOptions.Match, new object[] { DBNull.Value }, "2", DBNull.Value, -1, 2);
                Check(db, "IX", DbRangeOptions.Prefix, one, "34", 1, 3, 4);
                Check(db, "Rev", DbRangeOptions.Default, new object[0], "76543", DBNull.Value, -1, -1);
                Check(db, "Rev", DbRangeOptions.Match, one, "4", 1, 4, -1);
                Check(db, "Leading", DbRangeOptions.Match, one, "34", 1, 3, 4);
                Check(db, "Leading", DbRangeOptions.Default, one, "34567", DBNull.Value, -1, -1);
                try
                {
                    Check(db, "IX", DbRangeOptions.Default, one, "", 1, -1, -1);
                    throw new Exception("Invalid composite range accepted.");
                }
                catch (SqlCeException e) { if (e.NativeError != 0 || e.HResult != -2147024809) throw; }
            }
        }
        finally { System.IO.File.Delete(path); }
    }
}
