using System;
using System.Data.SqlServerCe;

public static class PagingTests
{
    static void Rows(SqlCeCommand q, string sql, params int[] expected)
    {
        q.CommandText = sql;
        using (var reader = q.ExecuteReader())
        {
            foreach (int id in expected)
                if (!reader.Read() || reader.GetInt32(0) != id) throw new Exception("Wrong row for " + sql);
            if (reader.Read()) throw new Exception("Extra row for " + sql);
        }
    }

    static void Error(SqlCeCommand q, string sql, int code)
    {
        q.CommandText = sql;
        try { q.ExecuteScalar(); }
        catch (SqlCeException e)
        {
            if (e.NativeError == code && e.HResult == (code == 25547 ? -2147217900 : -2147467259)) return;
            throw;
        }
        throw new Exception("Expected error " + code + " for " + sql);
    }

    public static void Run(string cs)
    {
        using (var db = new SqlCeConnection(cs))
        {
            db.Open();
            using (var tx = db.BeginTransaction())
            using (var q = db.CreateCommand())
            {
                q.Transaction = tx;
                q.CommandText = "CREATE TABLE PageData (Id int PRIMARY KEY, Bucket int)";
                q.ExecuteNonQuery();
                for (int i = 1; i <= 8; i++)
                {
                    q.CommandText = "INSERT INTO PageData VALUES (" + i + ", " + ((i - 1) / 2) + ")";
                    q.ExecuteNonQuery();
                }

                const string select = "SELECT Id FROM PageData";
                const string ordered = select + " ORDER BY Id";
                const string page = ordered + " OFFSET ";
                Rows(q, page + "6 ROWS", 7, 8);
                Rows(q, page + "2147483648 ROWS");
                Rows(q, page + "(3/2) ROW FETCH FIRST 1 ROW ONLY", 2);
                Rows(q, page + "(5%2+2*2-1) ROWS FETCH NEXT 2 ROWS ONLY", 5, 6);
                Rows(q, "SELECT DISTINCT Bucket FROM PageData ORDER BY Bucket OFFSET 2 ROWS", 2, 3);
                Rows(q, "SELECT Bucket, COUNT(*) AS N FROM PageData GROUP BY Bucket ORDER BY Bucket DESC OFFSET 2 ROWS", 1, 0);
                Rows(q, select + " WHERE Id IN (" + page + "4 ROWS FETCH NEXT 2 ROWS ONLY) ORDER BY Id", 5, 6);
                Rows(q, "SELECT TOP (0) * FROM PageData");
                q.Parameters.AddWithValue("@start", 2);
                q.Parameters.AddWithValue("@size", 3);
                const string named = select + " WHERE Id > 1 ORDER BY Id DESC OFFSET @start ROWS FETCH NEXT @size ROWS ONLY";
                Rows(q, named, 6, 5, 4);
                q.Parameters["@start"].Value = 5;
                Rows(q, named, 3, 2);
                Rows(q, "SELECT TOP (@size) * FROM PageData ORDER BY Id", 1, 2, 3);
                q.Parameters.Clear();
                q.Parameters.AddWithValue("@a", 3);
                q.Parameters.AddWithValue("@b", 2);
                Rows(q, page + "? ROWS FETCH NEXT ? ROWS ONLY", 4, 5);
                q.Parameters.Clear();
                Error(q, select + " OFFSET 1 ROWS", 25649);
                Error(q, ordered + " FETCH FIRST 1 ROW ONLY", 25650);
                Error(q, "SELECT TOP (1) Id FROM PageData ORDER BY Id OFFSET 0 ROWS", 25651);
                Error(q, page + "-1 ROWS", 25652);
                Error(q, page + "Id ROWS", 25653);
                Error(q, page + "1.5 ROWS", 25653);
                Error(q, page + "0 ROWS FETCH NEXT 0 ROWS ONLY", 25654);
                Error(q, page + "0 ROWS FETCH NEXT -1 ROWS ONLY", 25629);
                Error(q, page + "0 ROWS FETCH NEXT 1.5 ROWS ONLY", 25630);
                Error(q, page + "(1/0) ROWS", 25901);
                Error(q, page + "(2147483647+1) ROWS", 25901);
                Error(q, select + " ORDER BY 1", 25547);
                q.CommandText = "SELECT * FROM PageData ORDER BY Id OFFSET 4 ROWS FETCH NEXT 2 ROWS ONLY";
                using (var rs = q.ExecuteResultSet(ResultSetOptions.Scrollable | ResultSetOptions.Updatable))
                {
                    if (!rs.Read() || rs.GetInt32(0) != 5) throw new Exception("Unexpected page start.");
                    rs.SetInt32(1, 99);
                    rs.Update();
                    if (!rs.Read() || rs.GetInt32(0) != 6 || rs.Read()) throw new Exception("Unexpected page end.");
                }
                Rows(q, select + " WHERE Bucket = 99", 5);
                tx.Rollback();
            }
        }
    }
}
