using System;
using System.Data;
using System.Data.SqlServerCe;

public static class NullRangeTests
{
    static void CheckBigIntRanges(SqlCeConnection db)
    {
        using (var q = db.CreateCommand())
        {
            q.CommandText = "CREATE TABLE WideSteps (Id int NOT NULL, K bigint NULL)";
            q.ExecuteNonQuery();
            q.CommandText = "CREATE INDEX IX_WideSteps ON WideSteps(K DESC)";
            q.ExecuteNonQuery();
            long[] keys = { long.MaxValue, 0, long.MinValue, 0, long.MaxValue - 1, long.MinValue + 1 };
            q.CommandText = "INSERT INTO WideSteps VALUES (@id, @k)";
            var id = q.Parameters.Add("@id", SqlDbType.Int);
            var key = q.Parameters.Add("@k", SqlDbType.BigInt);
            for (int i = 0; i <= keys.Length; i++)
            {
                id.Value = i;
                key.Value = i == keys.Length ? (object)DBNull.Value : keys[i];
                q.ExecuteNonQuery();
            }
            q.Parameters.Clear();
            db.Close();
            db.Open();
            foreach (string filter in new[] { "K >= @low", "K <= @high", "K > @low AND K < @high",
                "K <= @high AND K >= @low", "K BETWEEN @low AND @high" })
            {
                q.CommandText = "SELECT Id, K FROM WideSteps WHERE " + filter;
                if (filter.Contains("@low")) q.Parameters.Add("@low", SqlDbType.BigInt).Value = long.MinValue;
                if (filter.Contains("@high")) q.Parameters.Add("@high", SqlDbType.BigInt).Value = long.MaxValue;
                int seen = 0;
                using (var r = q.ExecuteReader())
                {
                    while (r.Read())
                    {
                        int i = r.GetInt32(0);
                        if (i >= keys.Length || (seen & (1 << i)) != 0 || r.GetInt64(1) != keys[i])
                            throw new Exception("Unexpected BIGINT range row for " + filter);
                        seen |= 1 << i;
                    }
                }
                if (seen != (filter.StartsWith("K > ") ? 58 : 63))
                    throw new Exception("Missing BIGINT range rows for " + filter + ": " + seen);
                q.Parameters.Clear();
            }
        }
    }

    static void CheckBounds(SqlCeConnection db, string filter, int expected)
    {
        using (var q = new SqlCeCommand("SELECT Id FROM Steps WHERE " + filter, db))
        using (var r = q.ExecuteReader())
        {
            int mask = 0;
            while (r.Read())
            {
                int bit = 1 << r.GetInt32(0);
                if ((mask & bit) != 0) throw new Exception("Repeated row for " + filter);
                mask |= bit;
            }
            if (mask != expected) throw new Exception("Unexpected rows for " + filter + ": " + mask);
        }
    }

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

    static void CheckTransaction(SqlCeConnection db)
    {
        using (var tx = db.BeginTransaction())
        using (var q = new SqlCeCommand("Steps", db, tx) { CommandType = CommandType.TableDirect, IndexName = "IX" })
        using (var write = new SqlCeCommand("INSERT INTO Steps VALUES (8,5,1)", db, tx))
        {
            write.ExecuteNonQuery();
            q.SetRange(DbRangeOptions.ExcludeNulls, null, null);
            using (var r = q.ExecuteReader())
            {
                if (!r.Read() || r.GetInt32(0) != 3) throw new Exception("Missing first transaction row.");
                write.CommandText = "INSERT INTO Steps VALUES (9,4,1)";
                write.ExecuteNonQuery();
                if (!r.Read() || r.GetInt32(0) != 4) throw new Exception("Lost position on staged insert.");
                write.CommandText = "DELETE FROM Steps WHERE Id=5";
                write.ExecuteNonQuery();
                string ids = "";
                while (r.Read()) ids += r.GetInt32(0);
                if (ids != "6798") throw new Exception("Unexpected transactional rows " + ids);
                if (!r.Seek(DbSeekOptions.FirstEqual, 4)) throw new Exception("Missing new index entry.");
                write.CommandText = "DELETE FROM Steps WHERE Id=9";
                write.ExecuteNonQuery();
                if (!r.Read()) throw new Exception("Missing deleted seek position.");
                try
                {
                    r.GetInt32(0);
                    throw new Exception("Deleted seek target remained visible.");
                }
                catch (SqlCeException e) { if (e.NativeError != 0 || e.HResult != -2147217885) throw; }
                if (!r.Read() || r.GetInt32(0) != 8) throw new Exception("Lost successor after deleted seek.");
                if (!r.Seek(DbSeekOptions.FirstEqual, 5) || !r.Read() || r.GetInt32(0) != 8)
                    throw new Exception("Failed to reposition after deletion.");
            }
            using (var r = q.ExecuteReader(CommandBehavior.SingleRow))
            {
                if (!r.Seek(DbSeekOptions.FirstEqual, 2) || !r.Read() || r.GetInt32(0) != 6 || r.Read())
                    throw new Exception("Transactional SingleRow seek failed.");
            }
            tx.Rollback();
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
                CheckBigIntRanges(db);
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
                CheckTransaction(db);
                CheckBounds(db, "K >= 1 AND K < 3", 120);
                CheckBounds(db, "K <= 3 AND K > 1", 224);
                CheckBounds(db, "K > 1 AND K < 3", 96);
                CheckBounds(db, "K BETWEEN 1 AND 1", 24);
                CheckBounds(db, "K > 2 AND K <= 1", 0);
                CheckBounds(db, "K >= 1 AND K <= 3 AND V = 2", 64);
                CheckBounds(db, "K >= 1 AND K < 3 OR K IS NULL", 126);
                CheckBounds(db, "V > 1 AND V < 2147483647", 196);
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
